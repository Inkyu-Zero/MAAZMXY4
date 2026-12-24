using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Text.Json;
using MaaFramework.Binding;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;

namespace MFAAvalonia.Services;

/// <summary>Queue presentation only. The task result and retry budget are owned by the host.</summary>
public sealed record TaskRunFeedback(long RunId, string Phase = "prepare", long Confirmed = 0,
    int Retries = 0, int Restarts = 0, string Cause = "", int Slot = 0, bool Failed = false)
{
    public string Stage => Phase switch
    {
        "mind" => "切换心法", "enter" => "正在进关", "loading" => "等待加载",
        "playback" => "回放中", "return" => "确认返回", "retry" => "挑战重试",
        "restart" => "重启续跑", "confirmed" => "已确认返回", "answer" => "冒险答题",
        "settled" => "已确认结算", "native" => "执行任务", _ => "准备任务"
    };
    public bool PlaybackOnly { get; init; }
    public string LogMarker { get; init; } = "";
    public string FailureContext { get; init; } = "";
    public string Progress => (PlaybackOnly ? $"{Stage} · 已播放 {Confirmed} 次" : $"{Stage} · 已确认 {Confirmed} 轮")
        + (Retries == 0 ? "" : $" · 重试 {Retries} 次") + (Restarts == 0 ? "" : $" · 重启 {Restarts}/3");
    public string Advice
    {
        get
        {
            // Do not put worker messages, titles, file names or account data on the clipboard.
            var slot = Slot == 2 ? "第二" : Slot == 1 ? "第一" : "";
            if (Cause == "mind_bag_close_failed")
                return $"{slot}心法已选中，背包未能关闭。请手动关闭背包后重试。";
            string description = TaskAttempt.Describe(Cause, null);
            return description != Cause ? description : "任务未能完成。请查看本轮日志，检查连接和起始界面后重试。";
        }
    }
    public string SafeSummary => $"小助手 · 运行 {RunId} · {Progress}\n"
        + (LogMarker.Length == 0 ? "" : $"{FailureContext} {LogMarker}\n") + Advice;

    internal TaskRunFeedback OnFailure(DragItemViewModel item)
    {
        if (LogMarker.Length != 0) return this;
        // Use the ordinal of the public definition, never an account, display name, filename or window title.
        var source = MaaProcessor.Interface;
        int index = source?.Task?.FindIndex(t => t.Name == item.InterfaceItem?.Name && t.Entry == item.InterfaceItem?.Entry) ?? -1;
        var task = index < 0 ? "任务" : $"任务 {index + 1:D2}";
        var version = source?.Version is { } label && Version.TryParse(label.Split('-')[0], out var release)
            ? $"v{release} · " : "";
        var marker = $"[#{Guid.NewGuid().ToString("N")[..12]}]";
        var context = $"{version}{task} · {DateTime.Now:MM-dd HH:mm:ss}";
        if (item.OwnerViewModel is { } owner && owner.Processor.LogItemViewModels != null)
            owner.AddLog($"error: {marker} {context} · {Progress}。{Advice} {TaskAttempt.ScreenshotHint}");
        return this with { Failed = true, LogMarker = marker, FailureContext = context };
    }
}

/// <summary>One reporter per host item. A processor can have multiple workers over
/// its lifetime. Only the active native job may advance the current item's display.</summary>
public sealed class TaskRunReporter(MaaProcessor processor, DragItemViewModel? item, long runId) : IDisposable
{
    private sealed class Slot { public TaskRunReporter? Active; }
    private static readonly ConditionalWeakTable<MaaProcessor, Slot> Slots = new();
    private readonly Slot _slot = Slots.GetValue(processor, static _ => new());
    private TaskRunFeedback _report = new(runId);
    private long _job;
    // Only presentation deduplication. The task runner owns the actual success count.
    private readonly Queue<Guid> _recentRounds = new();
    private const int RecentRoundLimit = 64;
    private bool _managed;
    private const string Prefix = "[task_progress] ";

    public TaskRunReporter Begin(bool inputOnly)
    {
        lock (_slot)
        {
            _slot.Active = this;
            _job = 0;
            _recentRounds.Clear();
            _managed = false;
            Publish(_report with { Phase = inputOnly ? "playback" : "prepare", PlaybackOnly = inputOnly, Cause = "", Slot = 0,
                Restarts = 0, Retries = 0 });
        }
        return this;
    }

    public static void Bind(MaaProcessor owner, long job)
    {
        if (!Slots.TryGetValue(owner, out var slot)) return;
        lock (slot)
        {
            if (slot.Active is not { } active) return;
            active._job = job;
            if (active._report.Phase == "prepare") active.Publish(active._report with { Phase = "native" });
        }
    }

    public static void UseManagedCounts(MaaProcessor owner)
    {
        if (!Slots.TryGetValue(owner, out var slot)) return;
        lock (slot)
            if (slot.Active is { } active) active._managed = true;
    }

    public static void Update(MaaProcessor owner, Func<TaskRunFeedback, TaskRunFeedback> change)
    {
        if (!Slots.TryGetValue(owner, out var slot)) return;
        lock (slot)
            if (slot.Active is { } active) active.Publish(change(active._report));
    }

    public static string Failure(MaaProcessor owner, string fallback = "task_failed")
    {
        if (TaskAttempt.Describe(fallback, null) == fallback) fallback = "task_failed";
        if (!Slots.TryGetValue(owner, out var slot)) return TaskAttempt.Describe(fallback, null);
        lock (slot)
        {
            if (slot.Active is not { } active) return TaskAttempt.Describe(fallback, null);
            if (active._report.Cause.Length == 0)
                active.Publish(active._report with { Cause = fallback });
            return active._report.Advice;
        }
    }

    public static bool Consume(MaaProcessor owner, string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        if (line.Length > 512 || !Slots.TryGetValue(owner, out var slot)) return true;
        try
        {
            using var document = JsonDocument.Parse(line.AsMemory(Prefix.Length));
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("job", out var job)
                || !job.TryGetInt64(out var id) || id <= 0 || !json.TryGetProperty("stage", out var stage)) return true;
            lock (slot)
            {
                if (slot.Active is not { } active || active._job != id) return true;
                var report = active._report;
                string? phase = stage.GetString();
                if (phase == "failure")
                {
                    var reason = json.TryGetProperty("reason", out var reasonField) ? reasonField.GetString() ?? "" : "";
                    int selected = json.TryGetProperty("slot", out var method) && method.TryGetInt32(out var n) && n is 1 or 2 ? n : 0;
                    if (TaskAttempt.Describe(reason, null) != reason)
                        active.Publish(report with { Cause = reason, Slot = selected });
                }
                else if (phase == "confirmed")
                {
                    if (!active._managed && json.TryGetProperty("run", out var run) && run.TryGetGuid(out var round)
                        && round != Guid.Empty && !active._recentRounds.Contains(round))
                    {
                        if (active._recentRounds.Count == RecentRoundLimit) active._recentRounds.Dequeue();
                        active._recentRounds.Enqueue(round);
                        active.Publish(report with { Phase = phase, Confirmed = report.Confirmed + 1, Cause = "" });
                    }
                }
                else if (phase is "mind" or "enter" or "loading" or "playback" or "return" or "retry" or "answer")
                {
                    int retries = json.TryGetProperty("retries", out var attempt) && attempt.TryGetInt32(out var r) && r >= 0 ? r : 0;
                    active.Publish(report with { Phase = phase, Retries = retries, Cause = "",
                        Restarts = report.Phase == "confirmed" ? 0 : report.Restarts });
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { }
        return true;
    }

    private void Publish(TaskRunFeedback report)
    {
        if (report == _report && report.Phase != "prepare") return;
        _report = report;
        if (item == null) return;
        DispatcherHelper.PostOnMainThread(() =>
        {
            if (item.RunId != report.RunId) return;
            var display = report.PlaybackOnly ? report with { Confirmed = item.CompletedRunCount } : report;
            if (item.IsRunRunning) item.Feedback = display;
            else if (item.IsRunFailed || item.IsRunStopped && report.Cause == "unbound_script")
            {
                item.Feedback = item.Feedback is { Failed: true } existing
                    ? display with { Failed = true, LogMarker = existing.LogMarker, FailureContext = existing.FailureContext }
                    : display.OnFailure(item);
            }
        });
    }

    public void Dispose()
    {
        lock (_slot)
        {
            if (ReferenceEquals(_slot.Active, this)) _slot.Active = null;
            _job = 0;
        }
    }
}
