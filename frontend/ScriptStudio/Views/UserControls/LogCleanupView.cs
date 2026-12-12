using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MFAAvalonia.Helper;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Services;

namespace MFAAvalonia.Views.UserControls;

public sealed class LogCleanupView : UserControl
{
    private readonly LogCleanup _cleanup;
    private readonly ToggleSwitch _retention = new() { Name = "LogRetentionEnabled", Content = "启用日志滚动刷新" };
    private readonly TextBlock _retentionStatus = new() { Name = "LogRetentionStatus", TextWrapping = TextWrapping.Wrap, Opacity = .8 };
    private readonly Button _preview = new() { Name = "LogCleanupPreview", Content = "清空日志…" };
    private readonly Button _confirm = new() { Name = "LogCleanupConfirm", Content = "确认清空", IsVisible = false };
    private readonly Button _cancel = new() { Name = "LogCleanupCancel", Content = "取消", IsVisible = false };
    private readonly TextBlock _status = new() { Name = "LogCleanupStatus", TextWrapping = TextWrapping.Wrap, Opacity = .8 };
    private readonly TextBlock _usage = new() { Name = "LogUsage", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _storage = new() { Name = "StorageUsage", TextWrapping = TextWrapping.Wrap };
    private readonly Button _measure = new() { Name = "MeasureStorage", Content = "统计占用" };
    private readonly Button _history = new() { Name = "PreviewHistory", Content = "查看可清理记录" };
    private readonly ComboBox _days = new() { Name = "HistoryDays", ItemsSource = new[] { "保留 7 天", "保留 30 天", "保留 90 天" }, SelectedIndex = 1 };
    private LogCleanup.HistoryPlan? _historyPlan;
    private LogCleanup.Plan? _plan;
    private CancellationTokenSource? _operation;
    private bool _attached;
    private bool _updatingRetention, _savingRetention;
    private int _generation;

    public LogCleanupView() : this(new LogCleanup(AppPaths.DataRoot)) { }
    public LogCleanupView(LogCleanup cleanup)
    {
        _cleanup = cleanup;
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "日志清理", FontSize = 16, FontWeight = FontWeight.SemiBold });
        _retention.Classes.Add("Switch");
        panel.Children.Add(_retention);
        panel.Children.Add(new TextBlock
        {
            Text = "所有实例共用，默认开启。超过 64 MiB 时回收最旧的已关闭日志块，使用中的文件可能暂时超出目标。关闭后仍记录日志。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(_usage);
        panel.Children.Add(_retentionStatus);
        panel.Children.Add(new TextBlock
        {
            Text = "清空日志前请停止任务和录制。使用中或已变更的文件会保留。截图和任务记录单独统计。",
            TextWrapping = TextWrapping.Wrap
        });
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { _preview, _confirm, _cancel })
        { button.Padding = new Thickness(12, 7); button.Margin = new Thickness(0, 0, 8, 4); buttons.Children.Add(button); }
        panel.Children.Add(buttons); panel.Children.Add(_status);
        var more = new StackPanel { Spacing = 8 };
        more.Children.Add(_measure);
        more.Children.Add(_storage);
        more.Children.Add(new TextBlock
        {
            Text = "只清理已结束的任务记录。未完成、恢复中和无法确认的记录会保留，截图和策略缓存仅统计大小。",
            TextWrapping = TextWrapping.Wrap
        });
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var control in new Control[] { _days, _history })
        { control.Margin = new Thickness(0, 0, 6, 4); actions.Children.Add(control); }
        more.Children.Add(actions);
        var details = new Expander { Header = "占用明细与任务历史", Content = more, HorizontalAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(details);
        Content = panel;
        _measure.Click += async (_, _) => await MeasureAsync();
        _history.Click += async (_, _) => await PreviewHistoryAsync();
        _days.SelectionChanged += (_, _) => { if (_historyPlan != null) CancelPreview(); };
        details.Collapsed += (_, _) => { if (_historyPlan != null) CancelPreview(); };
        _status.Text = LogCleanup.IsSupported ? "点击后先查看数量和大小，确认后才删除。" : "日志清理目前支持 Windows 客户端。";
        _preview.IsEnabled = LogCleanup.IsSupported;
        _preview.Click += async (_, _) => await PreviewAsync();
        _confirm.Click += async (_, _) => await ConfirmAsync();
        _cancel.Click += (_, _) => CancelPreview();
        _retention.IsCheckedChanged += async (_, _) =>
        {
            if (!_updatingRetention && !_savingRetention && _attached)
                await SetRetentionEnabledAsync(_retention.IsChecked == true);
        };
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            LogRetention.SettingChanged += OnRetentionChanged;
            LogRetention.UsageChanged += OnUsageChanged;
            _retentionStatus.Text = _savingRetention ? "正在保存…" : "";
            RefreshRetention();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            LogRetention.SettingChanged -= OnRetentionChanged;
            LogRetention.UsageChanged -= OnUsageChanged;
            _storage.Text = "";
            _attached = false; _generation++; _operation?.Cancel(); ResetPreview();
            _status.Text = "已离开日志清理。再次操作时请重新查看。";
        };
    }

    private void OnRetentionChanged() => Dispatcher.UIThread.Post(() => { if (_attached) RefreshRetention(); });
    private void OnUsageChanged() => Dispatcher.UIThread.Post(() => { if (_attached) ShowUsage(); });
    private void ShowUsage()
    {
        var current = LogRetention.CurrentUsage;
        _usage.Text = !LogRetention.Enabled ? "自动回收已关闭，可手动查看日志用量。"
            : current == null || current.FullScans == 0 ? "正在建立日志索引…"
            : $"日志 {FormatSize(current.Bytes)} / 64 MiB · {current.Files} 个文件" +
              (current.Error.Length == 0 ? "" : " · 部分日志暂时无法统计");
    }
    private void RefreshRetention()
    {
        ShowUsage();
        _updatingRetention = true;
        try { _retention.IsChecked = LogRetention.Enabled; }
        finally { _updatingRetention = false; }
        _retention.IsEnabled = LogCleanup.IsSupported && !_savingRetention;
    }
    public async Task SetRetentionEnabledAsync(bool enabled)
    {
        if (_savingRetention || !_attached || !LogCleanup.IsSupported) return;
        _savingRetention = true; _retention.IsEnabled = false;
        _retentionStatus.Text = "正在保存…";
        try
        {
            await LogRetention.SetEnabledAsync(enabled);
            if (_attached) _retentionStatus.Text = LogRetention.Enabled ? "已启用自动滚动回收。" : "已关闭自动滚动回收。";
        }
        catch (Exception error)
        {
            LoggerHelper.Warning("日志滚动设置未完成：" + error.Message);
            if (_attached) _retentionStatus.Text = "设置未完成：" + error.Message;
        }
        finally
        {
            _savingRetention = false;
            if (_attached) RefreshRetention();
        }
    }

    public Task MeasureAsync() => RunAsync(async (token, generation) =>
    {
        ResetPreview(); _status.Text = "正在统计任务记录、截图和策略缓存…";
        var usage = await Task.Run(() => _cleanup.MeasureStorage(token), token);
        if (!IsCurrent(generation)) return;
        _storage.Text = $"任务记录  {FormatSize(usage.Rounds)}\n游戏管理  {FormatSize(usage.Management)}\n"
            + $"截图与错误图  {FormatSize(usage.Images)}\n策略缓存  {FormatSize(usage.Strategy)}";
        _status.Text = usage.Skipped == 0 ? "统计完成，未删除文件。" : $"统计完成，已跳过 {usage.Skipped} 项。";
    });

    public Task PreviewHistoryAsync() => RunAsync(async (token, generation) =>
    {
        ResetPreview(); _status.Text = "正在筛选已结束的历史记录…";
        var retain = _days.SelectedIndex switch { 0 => 7, 2 => 90, _ => 30 };
        var plan = await Task.Run(() => _cleanup.InspectHistory(retain, token), token);
        if (!IsCurrent(generation)) return;
        _historyPlan = plan;
        _status.Text = plan.Files == 0 ? $"没有可清理的 {retain} 天前记录。"
            : $"{retain} 天前已结束的任务记录共 {plan.Files} 条，约 {FormatSize(plan.Bytes)}。确认后永久删除。";
        if (plan.Skipped > 0) _status.Text += $"另有 {plan.Skipped} 项无法核对，已跳过。";
        _confirm.Content = "确认清理记录";
        _confirm.IsVisible = _cancel.IsVisible = plan.Files > 0;
    });

    public Task PreviewAsync() => RunAsync(async (token, generation) =>
    {
        ResetPreview(); _status.Text = "正在统计日志…";
        var plan = await Task.Run(() => _cleanup.Inspect(token), token);
        if (!IsCurrent(generation)) return;
        _plan = plan;
        if (!LogRetention.Enabled) _usage.Text = $"日志 {FormatSize(plan.Bytes)} · {plan.Files} 个文件（手动统计）";
        var unavailable = plan.Unavailable == 0 ? "" : $"另有 {plan.Unavailable} 项无法读取或属于链接，已跳过。";
        _status.Text = plan.Files == 0 ? "没有找到可清理的日志文件。" + unavailable
            : $"发现 {plan.Files} 个日志，约 {FormatSize(plan.Bytes)}。确认后永久删除；正在使用或确认前变化的文件会保留。" + unavailable;
        _confirm.IsVisible = _cancel.IsVisible = plan.Files > 0;
    });

    public Task ConfirmAsync() => RunAsync(async (token, generation) =>
    {
        if (_historyPlan is { Files: > 0 } history)
        {
            using var historyOwnership = BeginCleanup();
            ResetPreview(); _status.Text = "正在清理已结束的任务记录…";
            var removed = await Task.Run(() => _cleanup.ClearHistory(history, token));
            var report = $"已清理 {removed.Deleted} 条任务记录，释放约 {FormatSize(removed.Bytes)}，跳过 {removed.Skipped} 条。";
            if (removed.Cancelled) report += "其余清理已取消。";
            if (IsCurrent(generation)) { _storage.Text = ""; _status.Text = report; }
            LoggerHelper.Info("任务历史清理：" + report);
            return;
        }
        var plan = _plan;
        if (plan == null) { _status.Text = "请先查看要清理的日志。"; return; }
        using var ownership = BeginCleanup();
        ResetPreview(); _status.Text = "正在清理日志…";
        var result = await Task.Run(() => _cleanup.Clear(plan, token));
        var message = $"已清理 {result.Deleted} 个日志，释放约 {FormatSize(result.Bytes)}。";
        if (result.Skipped > 0) message += $"跳过 {result.Skipped} 个文件（正在使用、已变化、已移除或无权限）。";
        if (plan.Unavailable > 0) message += $"扫描时另有 {plan.Unavailable} 项未处理。";
        if (result.Cancelled) message += "其余清理已取消。";
        LoggerHelper.Info("日志清理：" + message);
        if (IsCurrent(generation)) { _status.Text = message; ShowUsage(); }
    });

    public void CancelPreview()
    { if (_operation == null) { ResetPreview(); _status.Text = "已取消，未删除日志。"; } }
    private void ResetPreview() { _plan = null; _historyPlan = null; _confirm.Content = "确认清空"; _confirm.IsVisible = _cancel.IsVisible = false; }
    private bool IsCurrent(int generation) => _attached && generation == _generation;

    private const string CleanupReason = "正在清理日志，请稍候再开始任务或录制。";
    private static IDisposable BeginCleanup()
    {
        lock (ScriptStudioGuard.SyncRoot)
        {
            ScriptStudioGuard.ThrowIfCapturing();
            if (MaaProcessor.Processors.Any(processor => processor.IsTaskRunActive))
                throw new InvalidOperationException("请先停止所有任务和录制，再清空日志。");
            // Some Python loggers reopen on each line. Reuse the existing start
            // gate rather than letting a new task race the file cleanup.
            ScriptStudioGuard.UpdateBlockReason = CleanupReason;
            return new CleanupOwnership();
        }
    }
    private sealed class CleanupOwnership : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            lock (ScriptStudioGuard.SyncRoot)
            {
                if (_disposed) return;
                _disposed = true;
                if (ScriptStudioGuard.UpdateBlockReason == CleanupReason) ScriptStudioGuard.UpdateBlockReason = "";
            }
        }
    }

    private async Task RunAsync(Func<CancellationToken, int, Task> action)
    {
        if (_operation != null || !_attached || !LogCleanup.IsSupported) return;
        using var operation = new CancellationTokenSource();
        _operation = operation; var generation = _generation;
        _measure.IsEnabled = _days.IsEnabled = _history.IsEnabled = _preview.IsEnabled = _confirm.IsEnabled = _cancel.IsEnabled = false;
        try { await action(operation.Token, generation); }
        catch (OperationCanceledException) { if (IsCurrent(generation)) _status.Text = "操作已取消。"; }
        catch (Exception error)
        {
            LoggerHelper.Warning("日志清理未完成：" + error.Message);
            if (IsCurrent(generation)) { ResetPreview(); _status.Text = "未完成：" + error.Message; }
        }
        finally
        {
            if (ReferenceEquals(_operation, operation))
            { _operation = null; _measure.IsEnabled = _days.IsEnabled = _history.IsEnabled = _preview.IsEnabled = _confirm.IsEnabled = _cancel.IsEnabled = LogCleanup.IsSupported; }
        }
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var unit = 0; var size = (double)bytes;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{size:F2} {units[unit]}";
    }
}
