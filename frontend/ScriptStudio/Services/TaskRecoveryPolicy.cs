using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MFAAvalonia.Services;

public enum TaskAttemptStatus { Success, Ready, Fatal, Recoverable, Cancelled }

public sealed record TaskAttempt(TaskAttemptStatus Status, string Reason = "")
{
    public static TaskAttempt Fatal(string reason) => new(TaskAttemptStatus.Fatal, reason);
    public const string ScreenshotHint = "如需协助，请截图保留出错时的游戏画面和这条任务日志，可遮住昵称、账号等信息。";
    public string? Detail { get; init; }
    public string FailureText => Detail ?? Describe(Reason, null);

    internal static string Describe(string cause, string? detail)
    {
        var (summary, action) = cause switch
        {
            "unknown" or "navigation_unknown" or "unrecognized_screen" =>
                ("小助手无法识别当前游戏界面。", "等画面加载完成，关闭遮挡菜单，再从任务起始界面重试。"),
            "timeout" or "budget" or "unreachable" or "transition_failed" or
            "navigation_timeout" or "navigation_budget" or "navigation_unreachable" or "navigation_transition_failed" =>
                ("导航未能到达预期界面。", "查看游戏是否还在加载或有弹窗遮挡入口，回到任务起始界面后重试。"),
            "unrecognized_dialog" or "navigation_unrecognized_dialog" =>
                ("小助手无法识别当前弹窗。", "查看弹窗内容，手动处理后再开始任务。"),
            "blocked_dialog" or "navigation_blocked" or "navigation_ambiguous" =>
                ("画面有阻断提示或识别结果冲突。", "检查游戏中的提示，确认界面后再重试。"),
            "window_lost" or "window_connection_lost" =>
                ("与已选择的游戏窗口失去连接。", "确认盒子已打开，在连接设置中重新选择游戏窗口。"),
            "capture_unavailable" or "white_screen" =>
                (cause == "white_screen" ? "游戏画面持续白屏。" : "连续获取游戏画面失败。", "还原盒子窗口，确认小助手预览能显示游戏画面后重试。"),
            "navigation_bag_entry_missing" =>
                ("未识别到背包入口，尚未切换心法。", "请确认背包图标可见、没有遮挡，保持盒子窗口稳定后重试。"),
            "mind_bag_close_failed" =>
                ("心法已选中，背包未能关闭。", "请手动关闭背包后重试。"),
            "mind_method_unconfirmed" =>
                ("未确认选中目标心法。", "请核对战前准备中的目标心法及解锁情况。"),
            "stage_paused" or "stage_settings_open" =>
                ("游戏仍在暂停或设置界面。", "关闭设置并恢复游戏后重试。"),
            "recording_changed" or "configuration_or_recording_error" =>
                ("任务配置或绑定的录制无法使用。", "检查当前任务的脚本绑定及执行设置。"),
            "victory_not_observed" =>
                ("回放结束时尚未识别到胜利结算。", "检查绑定脚本能否完成战斗，并留出等待结算的时间。"),
            "battle_failed" => ("本轮挑战失败。", "检查战斗脚本和本任务的失败重试设置。"),
            "battle_retry_exhausted" => ("本轮挑战已用完重试次数。", "检查战斗脚本和对手选择后重试。"),
            "battle_return_failed" => ("战败后未能返回任务界面。", "处理结算画面并回到任务起始界面后重试。"),
            "playback_failed" => ("绑定脚本回放失败。", "查看回放日志，检查脚本绑定和盒子窗口。"),
            "login_requires_attention" =>
                ("盒子登录或恢复未完成。", "核对当前登录或存档界面后重试。"),
            "window_layout" => ("盒子窗口没有达到任务要求的尺寸，请还原窗口后重新连接。", ""),
            "sweep_count_unknown" => ("未读到竞技场剩余挑战次数。", "请确认对手列表和次数可见，再开始扫荡。"),
            "sweep_target_missing" => ("竞技场仍有次数，但未找到可用的挑战按钮。", "请检查对手列表是否被弹窗遮挡。"),
            "sweep_limit" => ("扫荡未能用完挑战次数。", "请核对当前次数和对手列表后重试。"),
            "activity_timeout" => ("活动达到时限仍未识别到结算。", "请检查游戏是否暂停或卡在弹窗中。"),
            "activity_error" => ("活动流程异常中断。", "请检查活动是否开放，关闭浮窗后重试。"),
            "adventure_policy_unavailable" => ("所选答题策略无法加载。", "请重新安装同版完整客户端或改选 DP。"),
            "adventure_stalled" => ("冒险答题长时间没有进展。", "请保留当前局，检查题目和属性是否清晰。"),
            "unbound_script" => ("任务尚未绑定脚本。", "请在脚本库中选择脚本并绑定当前任务。"),
            "input_guard_failed" => ("后台输入保护未能正常结束。", "请检查盒子窗口和任务日志后重试。"),
            "task_failed" => ("本轮任务流程未完成。", "请检查任务起始界面、窗口连接及本轮日志。"),
            _ => (cause, "")
        };
        return string.Join(" ", new[] { string.IsNullOrWhiteSpace(detail) ? summary : detail, action }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }
}

public interface ITaskRestartLifecycle
{
    Task StopInputsAndAgentAsync(CancellationToken token);
    Task StopSelectedProcessAsync(CancellationToken token);
    Task StartSelectedProcessAsync(CancellationToken token);
    Task BindUniqueWindowAsync(CancellationToken token);
    Task ReconnectAsync(CancellationToken token);
    Task<TaskAttempt> ResumeAsync(int slot, CancellationToken token);
}

/// <summary>A recovery retry is still the same round and must not adopt a newly edited recording.</summary>
public sealed class TaskRecordingRevision
{
    public string? FileName { get; private set; }
    public string? Sha256 { get; private set; }

    public void Observe(JsonObject checkpoint)
    {
        if (checkpoint["recording_file"] == null && checkpoint["recording_sha256"] == null) return;
        var file = checkpoint["recording_file"]?.GetValue<string>();
        var hash = checkpoint["recording_sha256"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(file) || Path.GetFileName(file) != file || file.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
            || string.IsNullOrEmpty(hash) || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException("本轮录制版本标识无效。");
        if (FileName != null && (FileName != file || !string.Equals(Sha256, hash, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("recording_changed：本轮恢复期间脚本或绑定已修改，请重新开始任务。");
        FileName = file;
        Sha256 = hash.ToLowerInvariant();
    }

    public void Apply(JsonObject parameters)
    {
        if (FileName == null) return;
        parameters["expected_recording_file"] = FileName;
        parameters["expected_recording_sha256"] = Sha256;
    }
}

public sealed record TaskRecoveryOptions(bool Enabled, int MaxRetries, int SaveSlot, string ExePath)
{
    public static TaskRecoveryOptions Read(JsonObject parameters)
    {
        var policy = parameters["recovery"] as JsonObject;
        var enabled = policy?["enabled"]?.GetValue<bool>() ?? false;
        var retries = ReadInputInteger(policy?["max_retries"], 3);
        var slot = ReadInputInteger(policy?["save_slot"], 1);
        var path = policy?["exe_path"]?.GetValue<string>()?.Trim() ?? "";
        if (retries is < 1 or > 3 || slot is < 1 or > 99)
            throw new InvalidDataException("任务恢复次数必须为1～3，存档必须为1～99。");
        if (enabled && (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("启用任务恢复前，请填写游戏窗口所属程序的完整.EXE路径。");
        return new(enabled, retries, slot, path);
    }

    private static int ReadInputInteger(JsonNode? value, int fallback)
    {
        if (value == null) return fallback;
        if (value is JsonValue item)
        {
            if (item.TryGetValue<int>(out var numeric)) return numeric;
            if (item.TryGetValue<string>(out var text)
                && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out numeric)) return numeric;
        }
        throw new InvalidDataException("任务恢复次数和存档必须是整数。");
    }
}

public sealed record TaskProcessIdentity(int Pid, long StartedUtcTicks, string ExePath)
{
    public void RequireSame(TaskProcessIdentity current)
    {
        if (Pid != current.Pid || StartedUtcTicks != current.StartedUtcTicks
            || !string.Equals(Path.GetFullPath(ExePath), Path.GetFullPath(current.ExePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("游戏进程身份已变化，拒绝结束或替换其它进程。");
    }

    public void RequireConfiguredPath(string configuredPath)
    {
        if (!string.Equals(Path.GetFullPath(ExePath), Path.GetFullPath(configuredPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("恢复程序路径与所选游戏窗口所属进程不一致，请指定实际游戏EXE。");
    }
}

public sealed record TaskWindowIdentity(string Title, string ClassName)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(ClassName);
    public bool Matches(TaskWindowIdentity other) => IsValid && this == other;
}

public sealed record ManagedGameTarget(TaskProcessIdentity Process, nint Window, TaskWindowSize ClientSize,
    TaskWindowIdentity WindowIdentity);

public sealed record TaskWindowCandidate(nint Handle, int Pid, TaskWindowIdentity Identity,
    TaskWindowSize ClientSize, TaskWindowSize OuterSize, bool Visible, bool GeometryConsistent = true)
{
    public bool HasUsableBounds => GeometryConsistent && ClientSize.IsValid && OuterSize.IsValid
        && OuterSize.Width >= ClientSize.Width && OuterSize.Height >= ClientSize.Height;
}

/// <summary>A process can expose a temporary AIR window before its real game window.</summary>
public sealed class TaskWindowReadiness(int expectedPid, TaskWindowIdentity? expectedIdentity)
{
    private TaskWindowCandidate? _candidate;
    private TimeSpan _since;

    public bool MatchesTarget(TaskWindowCandidate window) => window.Handle != 0 && window.Pid == expectedPid
        && window.Visible && window.Identity.IsValid
        && (expectedIdentity != null ? expectedIdentity.Matches(window.Identity)
            : window.Identity.Title.StartsWith("造梦盒子", StringComparison.Ordinal));

    public TaskWindowCandidate? Observe(IEnumerable<TaskWindowCandidate> windows, TimeSpan elapsed)
    {
        // Keep uniqueness after identity filtering: an AIR splash is not a game
        // candidate, but two real game windows must never be resolved by order.
        var selected = TaskRecoveryPolicy.SelectUniqueWindow(windows.Where(MatchesTarget), w => w.Pid, expectedPid);
        if (!selected.Found || !selected.Window.HasUsableBounds)
        {
            _candidate = null;
            return null;
        }
        // Compare against the first observation, never accumulate one-pixel drift.
        var current = selected.Window;
        if (_candidate == null || current.Handle != _candidate.Handle || current.Identity != _candidate.Identity
            || !_candidate.ClientSize.CompatibleBounds(current.ClientSize)
            || !_candidate.OuterSize.NearSize(current.OuterSize))
        {
            _candidate = current;
            _since = elapsed;
        }
        return elapsed - _since >= TimeSpan.FromSeconds(1) ? current : null;
    }
}

/// <summary>Use one synchronous coordinate context; never carry a thread DPI change across await.</summary>
public static class TaskWindowCoordinates
{
    public static T InPhysicalPixels<T>(Func<nint, nint> setContext, Func<T> action)
    {
        var previous = setContext(new nint(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        if (previous == 0) throw new InvalidOperationException("无法统一游戏窗口的 DPI 坐标，未调整窗口。");
        try { return action(); }
        finally { setContext(previous); }
    }
}

public readonly record struct TaskWindowSize(int Width, int Height)
{
    public bool IsValid => Width is >= 1 and <= 32768 && Height is >= 1 and <= 32768;
    // Keep both bounds aligned with agent/window_geometry.py.
    private const int SizeTolerance = 8, LayoutTolerance = 8;
    public bool NearSize(TaskWindowSize other) => IsValid && other.IsValid
        && Math.Abs(Width - other.Width) <= SizeTolerance && Math.Abs(Height - other.Height) <= SizeTolerance;
    public bool CompatibleBounds(TaskWindowSize other) => NearSize(other) && SameNormalizedFrame(other);

    public bool SameNormalizedFrame(TaskWindowSize other)
    {
        Validate(); other.Validate();
        // Maa normalizes the short side to 720. Uniform AIR/DPI scaling is
        // harmless; changing the aspect ratio would change recorded positions.
        double scale = 720.0 / Math.Min(Width, Height);
        double otherScale = 720.0 / Math.Min(other.Width, other.Height);
        return Math.Abs(Math.Round(Width * scale) - Math.Round(other.Width * otherScale)) <= LayoutTolerance
            && Math.Abs(Math.Round(Height * scale) - Math.Round(other.Height * otherScale)) <= LayoutTolerance;
    }
    public void Validate()
    {
        if (!IsValid)
            throw new InvalidOperationException("游戏窗口尺寸无效，自动恢复已停止。");
    }

    public TaskWindowSize OuterSizeFor(TaskWindowSize currentClient, TaskWindowSize currentOuter)
    {
        Validate(); currentClient.Validate(); currentOuter.Validate();
        if (currentOuter.Width < currentClient.Width || currentOuter.Height < currentClient.Height)
            throw new InvalidOperationException("游戏窗口边框尺寸无效。");
        var target = new TaskWindowSize(checked(currentOuter.Width + Width - currentClient.Width),
            checked(currentOuter.Height + Height - currentClient.Height));
        target.Validate();
        return target;
    }
}

/// <summary>One outer MFA iteration owns its recovery budget; failures never complete an iteration.</summary>
public static class TaskRecoveryPolicy
{
    /// <summary>Wait for the old job to drain before allowing replacement of a lost game window.</summary>
    public static async Task<(T Result, bool TargetLost)> ObserveExecutionAsync<T>(Task<T> execution,
        Func<bool> targetLost, Action stopOldTask, CancellationToken token, TimeSpan? poll = null)
    {
        while (!execution.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            await Task.WhenAny(execution, Task.Delay(poll ?? TimeSpan.FromMilliseconds(500), token));
            token.ThrowIfCancellationRequested();
            if (execution.IsCompleted || !targetLost()) continue;
            stopOldTask();
            var stopped = await execution.WaitAsync(TimeSpan.FromSeconds(10), token);
            token.ThrowIfCancellationRequested();
            return (stopped, true);
        }
        return (await execution, false);
    }

    /// <summary>Confirm an idle controller remains disconnected while its previously verified target is unchanged.</summary>
    public static async Task<bool> ConfirmControllerLossAsync(Func<bool> sameVerifiedTarget, Func<bool> connected,
        CancellationToken token, Func<CancellationToken, Task>? delay = null)
    {
        delay ??= ct => Task.Delay(500, ct);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!sameVerifiedTarget() || connected()) return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return false; } // Failed identity inspection is not a verified fault.
            if (attempt < 2) await delay(token);
        }
        token.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>MFA serializes ordered option overrides as an array, even when Maa accepts one object.</summary>
    public static JsonObject MergePipelineOverrides(string? json)
    {
        var parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (parsed is JsonObject single) return (JsonObject)single.DeepClone();
        if (parsed is not JsonArray options)
            throw new InvalidDataException("任务任务参数必须是JSON对象或有序选项数组。");
        var result = new JsonObject();
        foreach (var option in options)
        {
            if (option is not JsonObject values)
                throw new InvalidDataException("任务任务的每个选项覆盖必须是JSON对象。");
            MergeObject(result, values);
        }
        return result;
    }

    private static void MergeObject(JsonObject destination, JsonObject source)
    {
        foreach (var item in source)
        {
            if (destination[item.Key] is JsonObject current && item.Value is JsonObject next)
                MergeObject(current, next);
            else
                destination[item.Key] = item.Value?.DeepClone(); // Lists such as next replace, never concatenate.
        }
    }

    public static void CompleteParameters(JsonObject parameters, TaskRecoveryOptions options, bool resume)
    {
        parameters["phase"] = resume ? "recovery_begin" : "begin";
        parameters["recovery"] = new JsonObject
        {
            ["enabled"] = options.Enabled, ["max_retries"] = options.MaxRetries,
            ["save_slot"] = options.SaveSlot, ["exe_path"] = options.ExePath
        };
        if (resume) parameters["save_slot"] = options.SaveSlot;
    }

    public static async Task<TaskProcessIdentity> WaitForStartedProcessAsync(int pid, string exePath,
        Func<TaskProcessIdentity?> readIdentity, Func<bool> hasExited, CancellationToken token,
        Action<string>? log = null, Func<TimeSpan>? elapsed = null, Func<CancellationToken, Task>? delay = null)
    {
        var clock = Stopwatch.StartNew();
        elapsed ??= () => clock.Elapsed;
        delay ??= ct => Task.Delay(100, ct);
        var waitingLogged = false;
        while (elapsed() < TimeSpan.FromSeconds(5))
        {
            token.ThrowIfCancellationRequested();
            if (hasExited()) throw new InvalidOperationException($"游戏进程启动后立即结束（PID={pid}）。");
            try
            {
                // MainModule can be null while the Windows loader starts the
                // process; it need not throw Win32Exception. Only this startup
                // wait tolerates absence. An actual mismatched path/PID still
                // fails immediately and never authorizes window binding.
                var identity = readIdentity();
                token.ThrowIfCancellationRequested();
                if (identity != null)
                {
                    if (identity.Pid != pid) throw new InvalidOperationException("启动进程身份不一致，未连接其它进程。");
                    identity.RequireConfiguredPath(exePath);
                    return identity;
                }
            }
            catch (Win32Exception)
            {
                // Windows may not expose MainModule until loader initialization completes.
            }
            if (!waitingLogged)
            {
                log?.Invoke($"游戏管理：新进程 PID={pid} 的程序路径尚未就绪，等待加载完成后再核验。");
                waitingLogged = true;
            }
            await delay(token);
        }
        token.ThrowIfCancellationRequested();
        throw new TimeoutException($"等待新启动的游戏进程身份超时（PID={pid}，5秒）；未连接窗口或发送登录输入。");
    }

    public static async Task<TaskAttempt> RestartAsync(ITaskRestartLifecycle lifecycle, int slot, CancellationToken token,
        Action? onReady = null)
    {
        token.ThrowIfCancellationRequested();
        await lifecycle.StopInputsAndAgentAsync(token);
        token.ThrowIfCancellationRequested();
        await lifecycle.StopSelectedProcessAsync(token);
        token.ThrowIfCancellationRequested();
        await lifecycle.StartSelectedProcessAsync(token);
        token.ThrowIfCancellationRequested();
        await lifecycle.BindUniqueWindowAsync(token);
        token.ThrowIfCancellationRequested();
        await lifecycle.ReconnectAsync(token);
        token.ThrowIfCancellationRequested();
        var result = await lifecycle.ResumeAsync(slot, token);
        token.ThrowIfCancellationRequested();
        if (result.Status == TaskAttemptStatus.Ready) onReady?.Invoke();
        return result;
    }

    public static bool SelectionAllowsRecovery(bool win32, bool unsupportedSelection, nint? selected,
        nint configured, nint expected) => win32 && !unsupportedSelection && expected != 0
        && (!selected.HasValue || selected.Value == expected) && (configured == 0 || configured == expected);

    public static void RequireExclusivePid(int pid, IEnumerable<int> otherRunningPids)
    {
        if (otherRunningPids.Contains(pid))
            throw new InvalidOperationException("其它运行实例也在使用该游戏进程，自动恢复已停止。");
    }

    public static (bool Found, T Window) SelectUniqueWindow<T>(IEnumerable<T> windows, Func<T, int> pid, int expectedPid)
    {
        var matching = windows.Where(window => pid(window) == expectedPid).Take(2).ToArray();
        if (matching.Length > 1)
            throw new InvalidOperationException("重启后匹配到多个游戏窗口，拒绝猜测目标。");
        return matching.Length == 1 ? (true, matching[0]) : (false, default!);
    }

    public static async Task<TaskAttempt> RunRoundAsync(
        TaskRecoveryOptions options,
        Func<CancellationToken, Task<TaskAttempt>> runRound,
        Func<int, int, CancellationToken, Task<TaskAttempt>> recover,
        CancellationToken token, Action<string>? beforeRestart = null)
    {
        token.ThrowIfCancellationRequested();
        var outcome = await runRound(token);
        var restarts = 0;
        while (outcome.Status == TaskAttemptStatus.Recoverable && options.Enabled)
        {
            token.ThrowIfCancellationRequested();
            if (outcome.Reason is not ("white_screen" or "window_lost" or "window_connection_lost" or "battle_failed" or "battle_retry_exhausted" or "battle_return_failed" or "task_failed"))
                return TaskAttempt.Fatal("不允许自动恢复的故障：" + outcome.Reason);
            // Game defeats retry inside the same running Pipeline. Process
            // recovery has a separate budget even for an unlimited task.
            if (restarts >= options.MaxRetries)
                return TaskAttempt.Fatal("本轮自动重启已达到上限。" + outcome.FailureText);
            restarts++;
            beforeRestart?.Invoke(outcome.FailureText);
            outcome = await recover(options.SaveSlot, restarts, token);
            token.ThrowIfCancellationRequested();
            if (outcome.Status == TaskAttemptStatus.Recoverable)
                return TaskAttempt.Fatal("重启恢复阶段失败，已停止：" + outcome.FailureText);
            if (outcome.Status == TaskAttemptStatus.Ready)
                outcome = await runRound(token);
        }
        token.ThrowIfCancellationRequested();
        return outcome;
    }

    public static TaskAttempt ReadCheckpoint(JsonObject state, string runId, string instanceId, bool resume)
    {
        if (!CheckpointBelongsTo(state, runId, instanceId))
            return TaskAttempt.Fatal("任务状态标识不匹配，未确认本轮完成。");
        var reason = state["reason"]?.GetValue<string>() ?? "";
        var status = state["status"]?.GetValue<string>();
        var outcome = status switch
        {
            "success" when !resume => new(TaskAttemptStatus.Success),
            "ready" when resume => new(TaskAttemptStatus.Ready),
            "recoverable" when !resume && reason is ("white_screen" or "window_lost" or "battle_failed" or "battle_retry_exhausted" or "battle_return_failed" or "task_failed") => new(TaskAttemptStatus.Recoverable, reason),
            "cancelled" => new(TaskAttemptStatus.Cancelled, reason),
            "fatal" or "failed" => TaskAttempt.Fatal(reason),
            _ => TaskAttempt.Fatal("任务没有留下可验证的成功状态。")
        };
        if (status is not ("fatal" or "failed" or "recoverable") ||
            outcome.Status is not (TaskAttemptStatus.Fatal or TaskAttemptStatus.Recoverable) || outcome.Reason != reason)
            return outcome;
        static string? Text(JsonNode? field) =>
            field is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var cause = Text(state["navigation_failure"]) ?? Text(state["failure_cause"]) ?? reason;
        return outcome with { Detail = TaskAttempt.Describe(cause, Text(state["message"])) };
    }

    public static bool CheckpointBelongsTo(JsonObject state, string runId, string instanceId) =>
        state["version"]?.GetValue<int>() == 1 && state["run_id"]?.GetValue<string>() == runId
        && state["instance_id"]?.GetValue<string>() == instanceId;

    public static bool IsCaptureLossCandidate(JsonObject state, string runId, string instanceId) =>
        CheckpointBelongsTo(state, runId, instanceId)
        && (state["status"]?.GetValue<string>() == "running"
            || (state["status"]?.GetValue<string>() == "fatal" && state["reason"]?.GetValue<string>() == "capture_unavailable"));
}
