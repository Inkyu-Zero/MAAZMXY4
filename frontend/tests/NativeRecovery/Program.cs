using System.Text.Json.Nodes;
using MFAAvalonia.Services;

var tests = new List<(string Name, Func<Task> Run)>();
var enabled = new TaskRecoveryOptions(true, 3, 1, Path.GetFullPath("game.exe"));
TaskAttempt Good() => new(TaskAttemptStatus.Success);
TaskAttempt White() => new(TaskAttemptStatus.Recoverable, "white_screen");
TaskAttempt Ready() => new(TaskAttemptStatus.Ready);
void Require(bool value) { if (!value) throw new Exception("Assertion failed"); }
async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
Task<TaskAttempt> NoRecovery(int slot, int attempt, CancellationToken token) => throw new Exception("Recovery must not run");
void Test(string name, Func<Task> run) => tests.Add((name, run));
void Sync(string name, Action action) => Test(name, () => { action(); return Task.CompletedTask; });

Sync("reusable timings exclude invalid jobs, hidden targets, reconnects, method and size changes", () =>
{
    var ctrl = new object();
    long now = 0;
    int calls = 0;
    var cache = new ScreencapTiming();
    var key = new ScreencapTiming.Target(42, 71, 940, 590, "FramePool");
    bool Capture() { calls++; now += calls%2 == 1 ? 1600 : 40; return true; }
    bool Cached(ScreencapTiming.Target? target) => cache.Measure(ctrl, target, Capture, default, () => now).Reused;
    var first = cache.Measure(ctrl, key, Capture, default, () => now);
    Require(!first.Reused && first.Result.FirstMs == 1600 && first.Result.NextMs == 40);
    Require(first.Result.Explain(false).Contains("首帧") && first.Result.Explain(false).Contains("恢复"));
    Require(Cached(key) && calls==2);
    now += 60000;
    Require(!Cached(key) && calls==4);
    ctrl = new object();
    Require(!Cached(key));
    Require(!Cached(key with { Width=1300 }));
    Require(!Cached(key with { Window=43 }));
    Require(!Cached(key with { Pid=99 }));
    Require(!Cached(key with { Mode="DXGI" }));
    Require(!Cached(null) && !Cached(null) && !Cached(key));
    now += 61000;
    int transitions=0;
    var bad = cache.Measure(ctrl, key, () => ++transitions>1, default, () => now);
    Require(!bad.Result.Valid && bad.Result.Explain(false).Contains("失败") && !Cached(key));
    var cts = new CancellationTokenSource();
    int probes = 0;
    try
    {
        cache.Measure(new object(), key, () => { cts.Cancel(); probes++; return true; }, cts.Token);
        throw new Exception("Cancellation was ignored");
    }
    catch (OperationCanceledException) { Require(probes == 1); }
    Require(!Cached(key));
});

Sync("infinite brush count uses native unlimited sentinel without changing action parameters", () =>
{
    var result = JsonNode.Parse(TaskScriptPlan.NormalizeRepeatLimits("{\"loop\":{\"max_hit\":-1,\"custom_action_param\":{\"max_hit\":-1}},\"finite\":{\"max_hit\":3}}"))!;
    Require(result["loop"]!["max_hit"]!.GetValue<long>() == uint.MaxValue);
    Require(result["finite"]!["max_hit"]!.GetValue<int>() == 3);
    Require(result["loop"]!["custom_action_param"]!["max_hit"]!.GetValue<int>() == -1);
    var array = JsonNode.Parse(TaskScriptPlan.NormalizeRepeatLimits("[{\"loop\":{\"max_hit\":-1}}]"))!;
    Require(array[0]!["loop"]!["max_hit"]!.GetValue<long>() == uint.MaxValue);
});

Test("success completes exactly one round", async () =>
{
    var calls = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled, _ => { calls++; return Task.FromResult(Good()); }, NoRecovery, default);
    Require(result.Status == TaskAttemptStatus.Success && calls == 1);
});
Test("disabled recovery stops after first failure", async () =>
{
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled with { Enabled = false }, _ => Task.FromResult(White()), NoRecovery, default);
    Require(result.Status == TaskAttemptStatus.Recoverable);
});
Test("fatal and unknown failures never restart", async () =>
{
    foreach (var outcome in new[] { TaskAttempt.Fatal("unaccepted"), new TaskAttempt(TaskAttemptStatus.Recoverable, "unknown_screen") })
    {
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled, _ => Task.FromResult(outcome), NoRecovery, default);
        Require(result.Status == TaskAttemptStatus.Fatal);
    }
});
Test("recovery retries same round without extra completion", async () =>
{
    var runs = 0; var restarts = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(++runs == 1 ? White() : Good()),
        (slot, attempt, _) => { Require(slot == 1 && attempt == 1); restarts++; return Task.FromResult(Ready()); }, default);
    Require(result.Status == TaskAttemptStatus.Success && runs == 2 && restarts == 1);
});
Test("terminal unknown navigation checkpoint follows failure toggle and bounded same-round recovery", async () =>
{
    var checkpoint = new JsonObject { ["version"] = 1, ["run_id"] = "round", ["instance_id"] = "default",
        ["status"] = "recoverable", ["reason"] = "task_failed", ["navigation_failure"] = "unknown", ["failure_phase"] = "navigate" };
    var failure = TaskRecoveryPolicy.ReadCheckpoint(checkpoint, "round", "default", false);
    Require(failure.Status == TaskAttemptStatus.Recoverable);
    Require(failure.FailureText.Contains("无法识别") && failure.FailureText.Contains("起始界面"));
    foreach (var restartEnabled in new[] { false, true })
    {
        var runs = 0; var restarts = 0; var notices = new List<string>();
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled with { Enabled = restartEnabled },
            _ => Task.FromResult(++runs == 1 ? failure : Good()),
            (slot, attempt, _) => { Require(notices.SequenceEqual(new[] { failure.FailureText })); Require(restartEnabled && slot == 1 && attempt == 1); restarts++; return Task.FromResult(Ready()); },
            default, notices.Add);
        Require(notices.Count == restarts);
        Console.WriteLine($"TRACE unknown navigation restart enabled={restartEnabled} runs={runs} restarts={restarts} result={result.Status}");
        Require(restartEnabled ? result.Status == TaskAttemptStatus.Success && runs == 2 && restarts == 1
                               : result.Status == TaskAttemptStatus.Recoverable && runs == 1 && restarts == 0);
    }
    var failedRuns = 0; var cappedRestarts = 0;
    var exhausted = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { failedRuns++; return Task.FromResult(failure); },
        (_, attempt, _) => { Require(attempt == ++cappedRestarts); return Task.FromResult(Ready()); }, default);
    Require(exhausted.Status == TaskAttemptStatus.Fatal && failedRuns == 4 && cappedRestarts == 3);
});
Sync("window failure details belong only to the current task and instance", () =>
{
    var state = new JsonObject { ["version"] = 1, ["run_id"] = "round", ["instance_id"] = "default",
        ["status"] = "fatal", ["reason"] = "window_layout", ["message"] = "盒子截图为 1280×720，请还原盒子窗口。" };
    var actual = TaskRecoveryPolicy.ReadCheckpoint(state, "round", "default", false);
    Require(actual.Status == TaskAttemptStatus.Fatal && actual.FailureText.Contains("1280×720") && actual.FailureText.Contains("还原"));
    Require(!TaskRecoveryPolicy.ReadCheckpoint(state, "other", "default", false).FailureText.Contains("1280×720"));
    state["status"] = "failed"; state["reason"] = "victory_not_observed"; state.Remove("message");
    Require(TaskRecoveryPolicy.ReadCheckpoint(state, "round", "default", false).FailureText.Contains("胜利结算"));
});
Test("unrecognized dialog failure uses the existing same-round restart budget", async () =>
{
    var checkpoint = new JsonObject { ["version"] = 1, ["run_id"] = "round", ["instance_id"] = "default",
        ["status"] = "recoverable", ["reason"] = "task_failed", ["navigation_failure"] = "unrecognized_dialog",
        ["failure_phase"] = "battle_monitor" };
    var failure = TaskRecoveryPolicy.ReadCheckpoint(checkpoint, "round", "default", false);
    Require(failure.Status == TaskAttemptStatus.Recoverable);
    foreach (var restartEnabled in new[] { false, true })
    {
        var runs = 0; var restarts = 0;
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled with { Enabled = restartEnabled },
            _ => Task.FromResult(++runs == 1 ? failure : Good()),
            (slot, attempt, _) => { Require(slot == 1 && attempt == 1); restarts++; return Task.FromResult(Ready()); }, default);
        Require(restartEnabled ? result.Status == TaskAttemptStatus.Success && runs == 2 && restarts == 1
                               : result.Status == TaskAttemptStatus.Recoverable && runs == 1 && restarts == 0);
    }
    var retries = 0;
    var exhausted = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(failure),
        (_, _, _) => { retries++; return Task.FromResult(Ready()); }, default);
    Require(exhausted.Status == TaskAttemptStatus.Fatal && retries == 3);
});
Test("confirmed controller loss needs repeated samples and the same verified target", async () =>
{
    var samples = 0;
    var persistent = await TaskRecoveryPolicy.ConfirmControllerLossAsync(() => true, () => { samples++; return false; },
        default, _ => Task.CompletedTask);
    Require(persistent && samples == 3);
    samples = 0;
    var transient = await TaskRecoveryPolicy.ConfirmControllerLossAsync(() => true, () => ++samples >= 2,
        default, _ => Task.CompletedTask);
    Require(!transient && samples == 2);
    var identityChecks = 0;
    var changed = await TaskRecoveryPolicy.ConfirmControllerLossAsync(() => ++identityChecks < 2, () => false,
        default, _ => Task.CompletedTask);
    Require(!changed);
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.ConfirmControllerLossAsync(
        () => true, () => false, cancel.Token, _ => Task.CompletedTask));
});
Test("controller loss restarts only through the verified host outcome", async () =>
{
    var failure = new TaskAttempt(TaskAttemptStatus.Recoverable, "window_connection_lost");
    var runs = 0; var restarts = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(++runs == 1 ? failure : Good()),
        (_, _, _) => { restarts++; return Task.FromResult(Ready()); }, default);
    Require(result.Status == TaskAttemptStatus.Success && runs == 2 && restarts == 1);
    var forged = new JsonObject { ["version"] = 1, ["run_id"] = "r", ["instance_id"] = "i",
        ["status"] = "recoverable", ["reason"] = "window_connection_lost" };
    Require(TaskRecoveryPolicy.ReadCheckpoint(forged, "r", "i", false).Status == TaskAttemptStatus.Fatal);
});
Test("three restart budget is enforced", async () =>
{
    var runs = 0; var restarts = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { runs++; return Task.FromResult(White()); },
        (_, attempt, _) => { Require(attempt == ++restarts); return Task.FromResult(Ready()); }, default);
    Require(result.Status == TaskAttemptStatus.Fatal && runs == 4 && restarts == 3);
});
Test("success resets the next MFA round budget", async () =>
{
    var restarts = 0;
    for (var round = 0; round < 2; round++)
    {
        var runs = 0;
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
            _ => Task.FromResult(++runs < 4 ? White() : Good()),
            (_, attempt, _) => { Require(attempt is >= 1 and <= 3); restarts++; return Task.FromResult(Ready()); }, default);
        Require(result.Status == TaskAttemptStatus.Success);
    }
    Require(restarts == 6);
});
Test("cancellation before task prevents all work", async () =>
{
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => throw new Exception("Task must not run"), NoRecovery, cancel.Token));
});
Test("stop during failed task prevents restart", async () =>
{
    using var cancel = new CancellationTokenSource();
    await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { cancel.Cancel(); return Task.FromResult(White()); }, NoRecovery, cancel.Token));
});
Test("stop during restart prevents retry input", async () =>
{
    using var cancel = new CancellationTokenSource(); var calls = 0;
    await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { calls++; return Task.FromResult(White()); },
        (_, _, _) => { cancel.Cancel(); return Task.FromResult(Ready()); }, cancel.Token));
    Require(calls == 1);
});
Test("startup failure ends recovery without another round", async () =>
{
    var calls = 0;
    await Throws<IOException>(() => TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { calls++; return Task.FromResult(White()); },
        (_, _, _) => throw new IOException("start failed"), default));
    Require(calls == 1);
});
Test("login fatal stops without replaying round", async () =>
{
    var calls = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { calls++; return Task.FromResult(White()); },
        (_, _, _) => Task.FromResult(TaskAttempt.Fatal("captcha")), default);
    Require(result.Status == TaskAttemptStatus.Fatal && calls == 1);
});
Test("a failure during restart login stops without a second restart", async () =>
{
    var calls = 0; var retries = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { calls++; return Task.FromResult(White()); },
        (_, _, _) => { retries++; return Task.FromResult(White()); }, default);
    Require(result.Status == TaskAttemptStatus.Fatal && retries == 1 && calls == 1);
});
Sync("stale and cross-instance checkpoints are rejected", () =>
{
    JsonObject State(string run, string instance, string status) => new() { ["version"] = 1, ["run_id"] = run, ["instance_id"] = instance, ["status"] = status };
    Require(TaskRecoveryPolicy.ReadCheckpoint(State("old", "a", "success"), "new", "a", false).Status == TaskAttemptStatus.Fatal);
    Require(TaskRecoveryPolicy.ReadCheckpoint(State("new", "b", "success"), "new", "a", false).Status == TaskAttemptStatus.Fatal);
    Require(TaskRecoveryPolicy.ReadCheckpoint(State("new", "a", "running"), "new", "a", false).Status == TaskAttemptStatus.Fatal);
    Require(TaskRecoveryPolicy.ReadCheckpoint(State("new", "a", "ready"), "new", "a", false).Status == TaskAttemptStatus.Fatal);
    Require(TaskRecoveryPolicy.ReadCheckpoint(State("new", "a", "success"), "new", "a", true).Status == TaskAttemptStatus.Fatal);
    var resumeFailure=State("new", "a", "recoverable"); resumeFailure["reason"]="task_failed";
    Require(TaskRecoveryPolicy.ReadCheckpoint(resumeFailure, "new", "a", true).Status == TaskAttemptStatus.Fatal);
    Require(TaskRecoveryPolicy.ReadCheckpoint(State("new", "a", "ready"), "new", "a", true).Status == TaskAttemptStatus.Ready);
});
Sync("only the selected PID and start identity can be ended", () =>
{
    var expected = new TaskProcessIdentity(12, 100, Path.GetFullPath("game.exe"));
    expected.RequireSame(expected);
    foreach (var wrong in new[] { expected with { Pid = 13 }, expected with { StartedUtcTicks = 101 }, expected with { ExePath = Path.GetFullPath("other.exe") } })
    {
        try { expected.RequireSame(wrong); throw new Exception("Identity should fail"); }
        catch (InvalidOperationException) { }
    }
});
Sync("configured executable cannot silently target a launcher", () =>
{
    var expected = new TaskProcessIdentity(12, 100, Path.GetFullPath("game.exe"));
    try { expected.RequireConfiguredPath(Path.GetFullPath("launcher.exe")); throw new Exception("Path should fail"); }
    catch (InvalidOperationException) { }
});
Sync("a changed selection cannot restart a previously verified target", () =>
{
    Require(TaskRecoveryPolicy.SelectionAllowsRecovery(true, false, 17, 17, 17));
    Require(TaskRecoveryPolicy.SelectionAllowsRecovery(true, false, null, 0, 17)); // Cleared after disconnect.
    Require(!TaskRecoveryPolicy.SelectionAllowsRecovery(false, false, 17, 17, 17));
    Require(!TaskRecoveryPolicy.SelectionAllowsRecovery(true, true, null, 0, 17));
    Require(!TaskRecoveryPolicy.SelectionAllowsRecovery(true, false, 18, 17, 17));
    Require(!TaskRecoveryPolicy.SelectionAllowsRecovery(true, false, 17, 18, 17));
    Require(!TaskRecoveryPolicy.SelectionAllowsRecovery(true, false, null, 0, 0));
});
Sync("other running instance sharing the PID blocks restart", () =>
{
    TaskRecoveryPolicy.RequireExclusivePid(12, new[] { 13, 14 });
    try { TaskRecoveryPolicy.RequireExclusivePid(12, new[] { 12, 14 }); throw new Exception("Shared process should fail"); }
    catch (InvalidOperationException) { }
});
Sync("old process windows are rejected and new ambiguity stops", () =>
{
    Require(!TaskRecoveryPolicy.SelectUniqueWindow(new[] { (Pid: 1, Handle: 11) }, w => w.Pid, 2).Found);
    var selected = TaskRecoveryPolicy.SelectUniqueWindow(new[] { (Pid: 1, Handle: 11), (Pid: 2, Handle: 21) }, w => w.Pid, 2);
    Require(selected.Found && selected.Window.Handle == 21);
    try { TaskRecoveryPolicy.SelectUniqueWindow(new[] { (Pid: 2, Handle: 21), (Pid: 2, Handle: 22) }, w => w.Pid, 2); throw new Exception("Ambiguity should fail"); }
    catch (InvalidOperationException) { }
});
Sync("policy rejects unreviewable paths and invalid limits", () =>
{
    foreach (var invalid in new[]
    {
        "{\"enabled\":true,\"exe_path\":\"game.exe\"}",
        "{\"enabled\":true,\"exe_path\":\"C:/game.cmd\"}",
        "{\"max_retries\":4}", "{\"save_slot\":0}"
    })
    {
        try { TaskRecoveryOptions.Read(new() { ["recovery"] = JsonNode.Parse(invalid) }); throw new Exception("Policy should fail"); }
        catch (InvalidDataException) { }
    }
    Require(!TaskRecoveryOptions.Read(new()).Enabled);
});
Sync("complete native parameters survive object replacement semantics", () =>
{
    var parameters = new JsonObject { ["file"] = "chosen.json", ["exit_mode"] = "battle_only" };
    TaskRecoveryPolicy.CompleteParameters(parameters, enabled, false);
    parameters["run_id"] = "nonce";
    Require(parameters["phase"]!.GetValue<string>() == "begin");
    Require(parameters["file"]!.GetValue<string>() == "chosen.json" && parameters["exit_mode"]!.GetValue<string>() == "battle_only");
    Require(parameters["recovery"]!["enabled"]!.GetValue<bool>());
    var defaults = new JsonObject();
    TaskRecoveryPolicy.CompleteParameters(defaults, enabled with { SaveSlot = 4 }, true);
    Require(defaults["phase"]!.GetValue<string>() == "recovery_begin");
    Require(defaults["file"] == null);
    Require(defaults["exit_mode"] == null);
    Require(defaults["save_slot"]!.GetValue<int>() == 4);
});
Sync("actual MaaToken ordered option array keeps file mode and enabled recovery inputs", () =>
{
    const string entry = "悬赏（任务）-初始化";
    JsonObject Override(JsonObject parameters) => new()
    {
        [entry] = new JsonObject { ["action"] = new JsonObject { ["param"] = new JsonObject { ["custom_action_param"] = parameters } } }
    };
    var serialized = new JsonArray
    {
        Override(new() { ["file"] = "@selected:strict" }),
        Override(new() { ["exit_mode"] = "battle_only" }),
        Override(new() { ["recovery"] = new JsonObject { ["enabled"] = true } }),
        Override(new() { ["recovery"] = new JsonObject { ["exe_path"] = enabled.ExePath } }),
        Override(new() { ["recovery"] = new JsonObject { ["save_slot"] = "4", ["max_retries"] = "2" } })
    }.ToJsonString();
    var merged = TaskRecoveryPolicy.MergePipelineOverrides(serialized);
    var parameters = merged[entry]!["action"]!["param"]!["custom_action_param"]!.AsObject();
    var options = TaskRecoveryOptions.Read(parameters);
    TaskRecoveryPolicy.CompleteParameters(parameters, options, false);
    Require(parameters["file"]!.GetValue<string>() == "@selected:strict");
    Require(parameters["exit_mode"]!.GetValue<string>() == "battle_only");
    Require(parameters["phase"]!.GetValue<string>() == "begin");
    Require(options.Enabled && options.SaveSlot == 4 && options.MaxRetries == 2 && options.ExePath == enabled.ExePath);
    Require(merged[entry]!["action"]!["param"]!["custom_action_param"]!["recovery"]!["enabled"]!.GetValue<bool>());
});
Sync("option merge respects order and replaces next lists", () =>
{
    var result = TaskRecoveryPolicy.MergePipelineOverrides("[{\"node\":{\"next\":[\"old\"],\"flag\":1}},{\"node\":{\"next\":[\"new\"],\"flag\":2}}]");
    Require(result["node"]!["flag"]!.GetValue<int>() == 2);
    Require(result["node"]!["next"]!.AsArray().Count == 1 && result["node"]!["next"]![0]!.GetValue<string>() == "new");
    Require(TaskRecoveryPolicy.MergePipelineOverrides("[]").Count == 0);
    Require(TaskRecoveryPolicy.MergePipelineOverrides("{}").Count == 0);
    try { TaskRecoveryPolicy.MergePipelineOverrides("[17]"); throw new Exception("Invalid option should fail"); }
    catch (InvalidDataException) { }
});
Sync("same round pins script filename and bytes across automatic recovery", () =>
{
    var first = new JsonObject { ["recording_file"] = "任务.json", ["recording_sha256"] = new string('a', 64) };
    var revision = new TaskRecordingRevision();
    revision.Observe(first);
    var retry = new JsonObject(); revision.Apply(retry);
    Require(retry["expected_recording_file"]!.GetValue<string>() == "任务.json");
    Require(retry["expected_recording_sha256"]!.GetValue<string>() == new string('a', 64));
    revision.Observe(new()); // Login ready has no new recording and cannot clear the pin.
    foreach (var changed in new[]
    {
        new JsonObject { ["recording_file"] = "other.json", ["recording_sha256"] = new string('a', 64) },
        new JsonObject { ["recording_file"] = "任务.json", ["recording_sha256"] = new string('b', 64) }
    })
    {
        try { revision.Observe(changed); throw new Exception("Changed script should stop recovery"); }
        catch (InvalidDataException) { }
    }
    Require(revision.Sha256 == new string('a', 64));
});
Sync("next MFA round can adopt a newly saved script revision", () =>
{
    var next = new TaskRecordingRevision();
    next.Observe(new() { ["recording_file"] = "new.json", ["recording_sha256"] = new string('b', 64) });
    Require(next.FileName == "new.json" && next.Sha256 == new string('b', 64));
});
Sync("only matching capture failures may be checked for positive window loss", () =>
{
    JsonObject State(string status, string reason, string run = "new") => new()
    {
        ["version"] = 1, ["run_id"] = run, ["instance_id"] = "default", ["status"] = status, ["reason"] = reason
    };
    Require(TaskRecoveryPolicy.IsCaptureLossCandidate(State("running", ""), "new", "default"));
    Require(TaskRecoveryPolicy.IsCaptureLossCandidate(State("fatal", "capture_unavailable"), "new", "default"));
    foreach (var state in new[] { State("fatal", "unknown_screen"), State("fatal", "recording_changed"),
        State("fatal", "blocked_dialog"), State("fatal", "navigation_blocked"),
        State("fatal", "not_accepted"), State("cancelled", "capture_unavailable"), State("running", "", "old") })
        Require(!TaskRecoveryPolicy.IsCaptureLossCandidate(state, "new", "default"));
});
Sync("client restoration accounts for borders without changing recording scale", () =>
{
    var original = new TaskWindowSize(1175, 737);
    var target = original.OuterSizeFor(new(1000, 600), new(1016, 639));
    Require(target == new TaskWindowSize(1191, 776));
    Require(original.OuterSizeFor(original, new(1191, 776)) == new TaskWindowSize(1191, 776));
    foreach (var invalid in new[] { new TaskWindowSize(0, 720), new TaskWindowSize(720, -1), new TaskWindowSize(40000, 720) })
    {
        try { invalid.OuterSizeFor(new(1000, 600), new(1016, 639)); throw new Exception("Invalid size should stop recovery"); }
        catch (InvalidOperationException) { }
    }
    try { original.OuterSizeFor(new(1000, 600), new(900, 639)); throw new Exception("Invalid border should stop recovery"); }
    catch (InvalidOperationException) { }
});

Test("new process may have no main module before it exposes the verified path", async () =>
{
    var reads = 0; var milliseconds = 0; var logs = new List<string>();
    var expected = new TaskProcessIdentity(9192, 100, enabled.ExePath);
    var actual = await TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
        () => ++reads < 3 ? null : expected, () => false, default, logs.Add,
        () => TimeSpan.FromMilliseconds(milliseconds), _ => { milliseconds += 100; return Task.CompletedTask; });
    Require(actual == expected && reads == 3 && milliseconds == 200 && logs.Count == 1);
});
Test("new process can alternate unavailable modules and Windows loader errors", async () =>
{
    var reads = 0;
    var expected = new TaskProcessIdentity(9192, 100, enabled.ExePath);
    var actual = await TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
        () => ++reads switch { 1 => throw new System.ComponentModel.Win32Exception(299), 2 => null, _ => expected },
        () => false, default, delay: _ => Task.CompletedTask);
    Require(actual == expected && reads == 3);
});
Test("a live process without a module times out and never becomes a verified target", async () =>
{
    var seconds = 0; var reads = 0;
    await Throws<TimeoutException>(() => TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
        () => { reads++; return null; }, () => false, default, elapsed: () => TimeSpan.FromSeconds(seconds),
        delay: _ => { seconds++; return Task.CompletedTask; }));
    Require(reads == 5 && seconds == 5);
});
Test("wrong startup path and PID fail immediately instead of being retried", async () =>
{
    foreach (var identity in new[] { new TaskProcessIdentity(42, 100, enabled.ExePath),
        new TaskProcessIdentity(9192, 100, Path.GetFullPath("unrelated.exe")) })
    {
        var reads = 0; var waits = 0;
        await Throws<InvalidOperationException>(() => TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
            () => { reads++; return identity; }, () => false, default,
            delay: _ => { waits++; return Task.CompletedTask; }));
        Require(reads == 1 && waits == 0);
    }
});
Test("cancellation while awaiting the main module prevents subsequent identity reads", async () =>
{
    using var cancel = new CancellationTokenSource(); var reads = 0;
    await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
        () => { reads++; return null; }, () => false, cancel.Token,
        delay: _ => { cancel.Cancel(); return Task.CompletedTask; }));
    Require(reads == 1);
});
Test("a process that exits during startup is never replaced or connected", async () =>
{
    var exited = false; var reads = 0;
    await Throws<InvalidOperationException>(() => TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
        () => { reads++; return null; }, () => exited, default,
        delay: _ => { exited = true; return Task.CompletedTask; }));
    Require(reads == 1 && exited);
});

Test("old native input and Agent finish before process termination", async () =>
{
    var lifecycle = new FakeLifecycle();
    var result = await TaskRecoveryPolicy.RestartAsync(lifecycle, 3, default);
    Require(result.Status == TaskAttemptStatus.Ready && lifecycle.Slot == 3);
    Require(string.Join(",", lifecycle.Calls) == "release,kill,start,bind,resize,connect,login");
});
Test("scheduled restart waits for startup identity then resumes the next round once", async () =>
{
    var reads = 0; var rounds = 0;
    var lifecycle = new FakeLifecycle { OnStart = async token =>
        await TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
            () => ++reads < 3 ? null : new(9192, 100, enabled.ExePath), () => false, token,
            delay: _ => Task.CompletedTask) };
    var resumed = await TaskRecoveryPolicy.RestartAsync(lifecycle, 1, default);
    Require(resumed.Status == TaskAttemptStatus.Ready);
    var outcome = await TaskRecoveryPolicy.RunRoundAsync(enabled, _ => { rounds++; return Task.FromResult(Good()); }, NoRecovery, default);
    Require(outcome.Status == TaskAttemptStatus.Success && rounds == 1 && reads == 3);
    Require(string.Join(",", lifecycle.Calls) == "release,kill,start,bind,resize,connect,login");
});
Test("failure restart uses the same startup wait without consuming another recovery attempt", async () =>
{
    var reads = 0; var rounds = 0; var recoveries = 0;
    var lifecycle = new FakeLifecycle { OnStart = async token =>
        await TaskRecoveryPolicy.WaitForStartedProcessAsync(9192, enabled.ExePath,
            () => ++reads < 3 ? null : new(9192, 100, enabled.ExePath), () => false, token,
            delay: _ => Task.CompletedTask) };
    var outcome = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(++rounds == 1 ? White() : Good()),
        async (slot, attempt, token) => { recoveries++; return await TaskRecoveryPolicy.RestartAsync(lifecycle, slot, token); }, default);
    Require(outcome.Status == TaskAttemptStatus.Success && rounds == 2 && recoveries == 1 && reads == 3);
});
Test("failed native input cleanup never kills the game", async () =>
{
    var lifecycle = new FakeLifecycle { FailAt = "release" };
    await Throws<IOException>(() => TaskRecoveryPolicy.RestartAsync(lifecycle, 1, default));
    Require(string.Join(",", lifecycle.Calls) == "release");
});
Test("cancellation at every lifecycle phase prevents subsequent work", async () =>
{
    var phases = new[] { "release", "kill", "start", "bind", "resize", "connect", "login" };
    for (var i = 0; i < phases.Length; i++)
    {
        using var cancel = new CancellationTokenSource();
        var lifecycle = new FakeLifecycle { CancelAfter = phases[i], Cancellation = cancel };
        await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.RestartAsync(lifecycle, 1, cancel.Token));
        Require(lifecycle.Calls.SequenceEqual(phases.Take(i + 1)));
    }
});
Test("window ambiguity prevents reconnect and login input", async () =>
{
    var lifecycle = new FakeLifecycle { FailAt = "bind" };
    await Throws<IOException>(() => TaskRecoveryPolicy.RestartAsync(lifecycle, 1, default));
    Require(string.Join(",", lifecycle.Calls) == "release,kill,start,bind");
});
Test("reconnect failure never attempts login", async () =>
{
    var lifecycle = new FakeLifecycle { FailAt = "connect" };
    await Throws<IOException>(() => TaskRecoveryPolicy.RestartAsync(lifecycle, 1, default));
    Require(string.Join(",", lifecycle.Calls) == "release,kill,start,bind,resize,connect");
});

Sync("countdown displays remaining seconds instead of elapsed recording time", () =>
{
    foreach (var state in new[] { "countdown", "resume_countdown" })
    {
        var text = StudioCapturePresentation.Title(new JsonObject { ["state"] = state, ["countdown_seconds"] = 2.1, ["elapsed_ms"] = 0 });
        Require(text.Contains("3 秒") && !text.Contains("0.0"));
    }
    Require(StudioCapturePresentation.Title(JsonNode.Parse("{\"state\":\"paused\",\"elapsed_ms\":1500}")!.AsObject()).Contains("1.5"));
});
JsonObject Recording() => new() { ["file"] = "test.json", ["path"] = "C:/project/recordings/test.json", ["sha256"] = new string('a', 64) };
Test("unbound task logs once and uses the host stopped path", async () =>
{
    var logs = new List<string>();
    var plan = new JsonObject { ["handled"] = true, ["stop_reason"] = "unbound_script", ["message"] = "请先绑定脚本，本次任务已结束。" };
    await Throws<OperationCanceledException>(() => { TaskScriptPlan.StopIfUnbound(plan, logs.Add, default); return Task.CompletedTask; });
    Require(logs.Count == 1 && logs[0].Contains("绑定脚本"));
    TaskScriptPlan.StopIfUnbound(new JsonObject { ["handled"] = false }, logs.Add, default);
    Require(logs.Count == 1);
});

Sync("ordinary tasks retain flow and receive the selected script on playback nodes", () =>
{
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "pipeline" }, ["recording"] = Recording(), ["playback_nodes"] = new JsonArray("Fight", "FightAgain") };
    var result = TaskScriptPlan.Prepare(plan, "Start", "{\"Start\":{\"next\":[\"Fight\"]},\"Fight\":{\"action\":{\"param\":{\"custom_action_param\":{\"repeat\":2}}}}}");
    Require(result.Entry == "Start" && result.Profile == null);
    foreach (var node in new[] { "Fight", "FightAgain" })
        Require(TaskScriptPlan.Parameters(result.Pipeline, node)["file"]!.GetValue<string>().EndsWith("test.json"));
    Require(TaskScriptPlan.Parameters(result.Pipeline, "Fight")["repeat"]!.GetValue<int>() == 2);
    Require(result.Pipeline["Start"]!["next"]![0]!.GetValue<string>() == "Fight");
});
Sync("replacement binding executes only a standalone native playback node", () =>
{
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "replace" }, ["recording"] = Recording() };
    var result = TaskScriptPlan.Prepare(plan, "UnrelatedTask", "{\"UnrelatedTask\":{\"next\":[\"Other\"]}}");
    Require(result.Entry != "UnrelatedTask" && result.Pipeline.Count == 1 && result.Profile == null);
    Require(result.Pipeline[result.Entry]!["action"]!["param"]!["custom_action"]!.GetValue<string>() == "battle_play");
    Require(result.Pipeline[result.Entry]!["next"]!.AsArray().Count == 0);
});
Sync("configured task profiles merge shared options without hardcoded task names", () =>
{
    var plan = JsonNode.Parse("{\"id\":\"task-custom\",\"profile\":{\"resume_entry\":\"LoginAgain\",\"parameters\":{\"playback_node\":\"Play\",\"execution\":{\"settings_node\":\"Settings\"},\"routes\":{\"done\":[\"Exit\"]},\"exit_mode\":\"done\"}}}")!.AsObject();
    var result = TaskScriptPlan.Prepare(plan, "MyEntry", "[{\"Settings\":{\"action\":{\"param\":{\"custom_action_param\":{\"file\":\"@selected\",\"recovery\":{\"enabled\":false}}}}}}]");
    var values = TaskScriptPlan.Parameters(result.Pipeline, "MyEntry");
    Require(values["file"]!.GetValue<string>() == "@selected" && values["task_binding_id"]!.GetValue<string>() == "task-custom");
    Require(values["playback_node"]!.GetValue<string>() == "Play" && values["routes"]!["done"]![0]!.GetValue<string>() == "Exit");
    Require(result.Profile!["resume_entry"]!.GetValue<string>() == "LoginAgain");
});

Sync("recorded return skips native exit and verifies the configured map scene", () =>
{
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "pipeline" },
        ["recording"] = Recording(), ["playback_nodes"] = new JsonArray("Fight"),
        ["playback_routes"] = new JsonObject { ["Fight"] = new JsonObject { ["recorded_return_next"] = new JsonArray("ConfirmMap") } } };
    var overrides = new JsonObject { ["Fight"] = new JsonObject { ["next"] = new JsonArray("Exit") } };
    TaskScriptPlan.Parameters(overrides, "脚本任务设置")["exit_mode"] = "recorded_return";
    var result = TaskScriptPlan.Prepare(plan, "Enter", overrides.ToJsonString());
    Require(result.Entry == "Enter" && result.Pipeline["Fight"]!["next"]![0]!.GetValue<string>() == "ConfirmMap");
    TaskScriptPlan.Parameters(overrides, "脚本任务设置")["exit_mode"] = "battle_only";
    result = TaskScriptPlan.Prepare(plan, "Enter", overrides.ToJsonString());
    Require(result.Pipeline["Fight"]!["next"]![0]!.GetValue<string>() == "Exit");
});
Test("unsupported recorded-return routes fail before starting a native task", async () =>
{
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "pipeline" },
        ["recording"] = Recording(), ["playback_nodes"] = new JsonArray("Fight") };
    var overrides = new JsonObject();
    TaskScriptPlan.Parameters(overrides, "脚本任务设置")["exit_mode"] = "recorded_return";
    await Throws<InvalidDataException>(() => { TaskScriptPlan.Prepare(plan, "Enter", overrides.ToJsonString()); return Task.CompletedTask; });
});

Sync("Win32 selection never guesses from enumeration order or shared window classes", () =>
{
    var windows = new (nint Handle, string Title, string ClassName)[]
        { (1,"Unrelated app","Chrome"), (2,"Game","Chrome"), (3,"Game","Chrome") };
    Require(Win32WindowSelection.SelectIndex(windows, null, null) == -1);
    Require(Win32WindowSelection.SelectIndex(windows, null, ("Game","Chrome")) == -1);
    Require(Win32WindowSelection.SelectIndex(windows, (3,"Game","Chrome"), null) == 2);
    Require(Win32WindowSelection.SelectIndex(windows, (1,"Closed game","Chrome"), null) == -1);
    Require(Win32WindowSelection.SelectIndex(windows, null, ("Unknown","Chrome")) == -1);
    Require(Win32WindowSelection.SelectIndex(new[] { windows[1] }, null, ("Game","Chrome")) == 0);
    Require(Win32WindowSelection.SelectIndex(new[] { windows[1] }, null, null) == -1);
});

Sync("managed memory threshold needs two samples and produces one pending request", () =>
{
    var options = new GameManagementOptions { RestartOnMemory = true };
    var schedule = new GameRestartSchedule(); var now = DateTimeOffset.UnixEpoch;
    Require(!schedule.Observe(options, 1_800_000_000, 1, now, true));
    Require(!schedule.Observe(options, 1_800_000_001, 1, now.AddSeconds(5), true));
    Require(schedule.Observe(options, 1_800_000_001, 1, now.AddSeconds(10), true));
    Require(schedule.PendingReason == "memory_limit");
    Require(!schedule.Observe(options, 2_000_000_000, 1, now.AddSeconds(15), true));
});
Sync("custom GB limit persists and old settings retain the 1.8 GB default", () =>
{
    Require(GameManagementOptions.Parse("{}").MemoryLimitBytes == 1_800_000_000);
    var options = GameManagementOptions.Parse("{\"MemoryLimitGb\":2.4,\"future\":17}");
    Require(options.MemoryLimitBytes == 2_400_000_000 && options.Extra!.ContainsKey("future"));
    Require(GameManagementOptions.Parse(System.Text.Json.JsonSerializer.Serialize(options)).MemoryLimitGb == 2.4m);
    Require(GameManagementOptions.Parse("{\"MemoryLimitGb\":-1}").MemoryLimitBytes == 1_800_000_000);
    Require((options with { MemoryLimitGb = decimal.MaxValue }).MemoryLimitBytes == 1_800_000_000);
    var schedule = new GameRestartSchedule(); var now = DateTimeOffset.UnixEpoch;
    options = options with { RestartOnMemory = true };
    Require(!schedule.Observe(options, 2_400_000_000, 1, now, true));
    Require(!schedule.Observe(options, 2_400_000_001, 1, now.AddSeconds(5), true));
    Require(schedule.Observe(options, 2_400_000_001, 1, now.AddSeconds(10), true));
});
Sync("idle monitoring does not collect pressure or trigger timed maintenance", () =>
{
    var options = new GameManagementOptions { RestartOnMemory=true, RestartOnInterval=true, IntervalMinutes=60 };
    var schedule = new GameRestartSchedule(); var now = DateTimeOffset.UnixEpoch;
    for (var minute=0; minute<180; minute++)
        Require(!schedule.Observe(options, 3_000_000_000, 1, now.AddMinutes(minute), false));
    Require(schedule.PendingReason == null && !schedule.MemoryRecoveryExhausted);
    Require(!schedule.Observe(options, 3_000_000_000, 1, now.AddHours(3), true));
    Require(schedule.Observe(options, 3_000_000_000, 1, now.AddHours(3).AddSeconds(5), true));
    Require(!schedule.Observe(options, 3_000_000_000, 1, now.AddHours(3).AddSeconds(10), false));
    Require(schedule.PendingReason == null);
    Require(!schedule.Observe(options, 3_000_000_000, 1, now.AddHours(3).AddSeconds(15), true));
    schedule.SuspendMemory();
    Require(!schedule.Observe(options, 3_000_000_000, 1, now.AddHours(3).AddSeconds(20), true));
});
Sync("interval is elapsed minutes and a replacement process starts a new interval", () =>
{
    var options = new GameManagementOptions { RestartOnInterval = true, IntervalMinutes = 60 };
    var schedule = new GameRestartSchedule(); var now = DateTimeOffset.UnixEpoch;
    Require(!schedule.Observe(options, 0, 1, now, true));
    Require(!schedule.Observe(options, 0, 1, now.AddMinutes(59), true));
    Require(schedule.Observe(options, 0, 1, now.AddMinutes(60), true));
    schedule.CompleteRestart(now.AddMinutes(60));
    Require(!schedule.Observe(options, 0, 2, now.AddMinutes(61), true));
    Require(!schedule.Observe(options, 0, 2, now.AddMinutes(120), true));
    Require(schedule.Observe(options, 0, 2, now.AddMinutes(121), true));
});
Sync("persistent memory pressure cannot cause an endless restart loop", () =>
{
    var options = new GameManagementOptions { RestartOnMemory = true };
    var schedule = new GameRestartSchedule(); var now = DateTimeOffset.UnixEpoch;
    for (var attempt = 1; attempt <= 3; attempt++)
    {
        Require(!schedule.Observe(options, 2_000_000_000, attempt, now, true));
        Require(schedule.Observe(options, 2_000_000_000, attempt, now.AddSeconds(5), true));
        schedule.CompleteRestart(now.AddSeconds(10)); now = now.AddSeconds(30);
    }
    Require(!schedule.Observe(options, 2_000_000_000, 4, now, true));
    Require(!schedule.Observe(options, 2_000_000_000, 4, now.AddSeconds(5), true));
    Require(schedule.MemoryRecoveryExhausted && schedule.PendingReason == null);
});
Test("managed defeat restarts the same round and completes only after confirmation", async () =>
{
    var calls = 0; var restarts = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(++calls == 1 ? new TaskAttempt(TaskAttemptStatus.Recoverable, "battle_failed") : Good()),
        (_, _, _) => { restarts++; return Task.FromResult(Ready()); }, default);
    Require(result.Status == TaskAttemptStatus.Success && calls == 2 && restarts == 1);
});
Sync("management stays disabled by default and requires a target for automation", () =>
{
    Require(!GameManagementOptions.Parse("{}").Enabled && !GameManagementFeatures.FirstUseTutorialEnabled);
    foreach (var json in new[] { "{\"IntervalMinutes\":0}", "{\"IntervalMinutes\":10081}", "{\"RestartOnFailure\":true}" })
    {
        try { GameManagementOptions.Parse(json); throw new Exception("Invalid settings accepted"); }
        catch (InvalidDataException) { }
    }
});

Test("lost-window interruption drains the old execution before recovery", async () =>
{
    var execution = new TaskCompletionSource<int>(); var stopped = 0;
    var observed = await TaskRecoveryPolicy.ObserveExecutionAsync(execution.Task, () => true,
        () => { stopped++; execution.SetResult(17); }, default, TimeSpan.FromMilliseconds(1));
    Require(observed.TargetLost && observed.Result == 17 && stopped == 1);
});
Test("user cancellation never requests a game restart", async () =>
{
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    await Throws<OperationCanceledException>(() => TaskRecoveryPolicy.ObserveExecutionAsync(
        new TaskCompletionSource<int>().Task, () => true, () => throw new Exception("Unexpected stop/restart"), cancel.Token));
});
Sync("managed native quotas stop at one confirmed round and preserve unrelated overrides", () =>
{
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "pipeline" },
        ["recording"] = Recording(), ["playback_nodes"] = new JsonArray("Fight"),
        ["management_profile"] = new JsonObject { ["entry"] = "Begin", ["success_node"] = "Done",
            ["resume_entry"] = "GameManagement_Resume", ["native_repeat"] = true, ["repeat_limit"] = 37,
            ["parameters"] = new JsonObject { ["phase"] = "begin", ["file"] = "@task", ["navigation"] = new JsonObject { ["kind"] = "stage" } } } };
    var result = TaskScriptPlan.PrepareManaged(plan, "Start", "{\"Done\":{\"post_delay\":42},\"Counter\":{\"max_hit\":37}}",
        new GameManagementOptions { RestartOnFailure=true,AccountName="account",RoleName="role" });
    Require(result.Entry == "Begin" && result.Limit == 37 && result.Pipeline["Done"]!["next"]!.AsArray().Count == 0);
    Require(result.Pipeline["Done"]!["post_delay"]!.GetValue<int>() == 42);
    Require(TaskScriptPlan.Parameters(result.Pipeline,"Begin")["expected_recording_sha256"]!.ToString() == Recording()["sha256"]!.ToString());
    Require(TaskScriptPlan.Parameters(result.Pipeline,"Begin")["game_management"]!["restart_on_failure"]!.GetValue<bool>());
    plan["management_profile"]!["repeat_limit"] = -1;
    result = TaskScriptPlan.PrepareManaged(plan,"Start","{\"Counter\":{\"max_hit\":-1}}",new());
    Require(result.Limit == long.MaxValue && result.Pipeline["Counter"]!["max_hit"]!.GetValue<long>() == uint.MaxValue);
    plan["management_profile"]!["native_repeat"] = false;
    Require(TaskScriptPlan.PrepareManaged(plan,"Start",null,new()).Limit == 1); // MFA owns its outer repetitions.
});
Sync("AFK overrides finite native quota and retry limit without changing saved input", () =>
{
    var raw = "{\"Counter\":{\"max_hit\":7},\"脚本任务设置\":{\"action\":{\"param\":{\"custom_action_param\":{\"afk_mode\":true,\"failure_retry\":{\"enabled\":false,\"max_retries\":0}}}}}}";
    var result = JsonNode.Parse(TaskScriptPlan.NormalizeRepeatLimits(raw, "Counter"))!;
    Require(result["Counter"]!["max_hit"]!.GetValue<long>() == uint.MaxValue);
    Require(TaskScriptPlan.Parameters(result.AsObject(), "脚本任务设置")["failure_retry"]!["max_retries"]!.GetValue<int>() == -1);
    Require(JsonNode.Parse(raw)!["Counter"]!["max_hit"]!.GetValue<int>() == 7);
});
Sync("compact round can share initializer and success boundary without losing pinned parameters", () =>
{
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "pipeline" },
        ["recording"] = Recording(), ["playback_nodes"] = new JsonArray("Fight"),
        ["management_profile"] = new JsonObject { ["entry"] = "Round", ["success_node"] = "Round",
            ["native_repeat"] = true, ["repeat_limit"] = 3,
            ["parameters"] = new JsonObject { ["phase"] = "begin",
                ["round_flow"] = new JsonObject { ["scene_node"] = "Scene", ["repeat_node"] = "Counter" } } } };
    var result = TaskScriptPlan.PrepareManaged(plan, "Round", "{\"Round\":{\"next\":[\"Round\",\"Stop\"]}}",
        new GameManagementOptions { RestartOnFailure = true });
    Require(result.Entry == "Round" && result.Limit == 3);
    Require(result.Pipeline["Round"]!["next"]!.AsArray().Count == 0);
    var values = TaskScriptPlan.Parameters(result.Pipeline, "Round");
    Require(values["round_flow"]!["scene_node"]!.ToString() == "Scene");
    Require(values["expected_recording_sha256"]!.ToString() == Recording()["sha256"]!.ToString());
    Require(values["game_management"]!["restart_on_failure"]!.GetValue<bool>());
});
Sync("legacy unlimited count implies in-game retries even with restart enabled", () =>
{
    var raw = """{"Counter":{"max_hit":-1},"脚本任务设置":{"action":{"param":{"custom_action_param":{"failure_retry":{"enabled":false,"max_retries":0}}}}}}""";
    var normalized = TaskScriptPlan.NormalizeRepeatLimits(raw, "Counter");
    Console.WriteLine("TRACE legacy unlimited normalized=" + normalized);
    Require(TaskScriptPlan.IsAfkMode(normalized));
    var plan = new JsonObject { ["binding"] = new JsonObject { ["mode"] = "pipeline" },
        ["recording"] = Recording(), ["playback_nodes"] = new JsonArray("Fight"),
        ["management_profile"] = new JsonObject { ["entry"] = "Begin", ["success_node"] = "Done",
            ["native_repeat"] = true, ["repeat_limit"] = -1,
            ["parameters"] = new JsonObject { ["failure_retry"] = new JsonObject { ["enabled"] = false, ["max_retries"] = 0 } } } };
    var result = TaskScriptPlan.PrepareManaged(plan, "Counter", raw, new() { RestartOnFailure = true });
    var settings = TaskScriptPlan.Parameters(result.Pipeline, "Begin");
    Require(settings["afk_mode"]?.GetValue<bool>() == true);
    Require(settings["failure_retry"]?["enabled"]?.GetValue<bool>() == true);
    Require(settings["failure_retry"]?["max_retries"]?.GetValue<int>() == -1);
    Require(result.Limit == long.MaxValue);
    plan["management_profile"]!["repeat_limit"]=7;
    Require(TaskScriptPlan.PrepareManaged(plan,"Counter",normalized,new()).Limit==long.MaxValue);
    plan["management_profile"]!["native_repeat"]=false;
    Require(TaskScriptPlan.PrepareManaged(plan,"Counter",normalized,new()).Limit==1); // Host owns the unlimited loop.
    var finite = """{"脚本任务设置":{"action":{"param":{"custom_action_param":{"afk_mode":false,"failure_retry":{"enabled":true,"max_retries":3}}}}}}""";
    var finitePlan=TaskScriptPlan.PrepareManaged(plan,"Begin",finite,new() { RestartOnFailure=true });
    Require(TaskScriptPlan.Parameters(finitePlan.Pipeline,"Begin")["failure_retry"]?["max_retries"]?.GetValue<int>()==3);
    Require(!TaskScriptPlan.IsAfkMode(finitePlan.Pipeline.ToJsonString()));
});
Test("process recovery remains bounded separately from unlimited in-game defeats", async () =>
{
    foreach (var reason in new[] { "battle_failed", "battle_retry_exhausted" })
    {
        var count = 0;
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
            _ => Task.FromResult(new TaskAttempt(TaskAttemptStatus.Recoverable, reason)),
            (_, _, _) => { count++; return Task.FromResult(Ready()); }, default);
        Require(count == 3 && result.Status == TaskAttemptStatus.Fatal);
    }
});
Test("AFK still bounds window-loss recovery", async () =>
{
    var count = 0;
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(new TaskAttempt(TaskAttemptStatus.Recoverable, "window_lost")),
        (_, _, _) => { count++; return Task.FromResult(Ready()); }, default);
    Require(count == 3 && result.Status == TaskAttemptStatus.Fatal);
});
Test("AFK alone never enables process restart", async () =>
{
    Require(!new GameManagementOptions().Enabled);
    foreach (var reason in new[] { "battle_failed", "battle_retry_exhausted", "battle_return_failed", "task_failed", "window_lost" })
    {
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled with { Enabled = false },
            _ => Task.FromResult(new TaskAttempt(TaskAttemptStatus.Recoverable, reason)), NoRecovery, default);
        Require(result.Status == TaskAttemptStatus.Recoverable);
    }
});
Sync("AIR and DPI scaling preserve normalized geometry but aspect changes do not", () =>
{
    Require(new TaskWindowSize(1148,720).SameNormalizedFrame(new TaskWindowSize(1176,738)));
    Require(new TaskWindowSize(940,590).SameNormalizedFrame(new TaskWindowSize(1880,1180)));
    Require(!new TaskWindowSize(1148,720).SameNormalizedFrame(new TaskWindowSize(1024,768)));
    new GameManagementOptions { SaveSlot = 8 }.Validate();
});

var gameIdentity = new TaskWindowIdentity("造梦盒子v1.9 - By Duskeye", "ApolloRuntimeContentWindow");
TaskWindowCandidate GameWindow(nint handle = 0xE1652, int pid = 20764) =>
    new(handle, pid, gameIdentity, new(1175, 737), new(1191, 776), true);
Sync("minor client jitter keeps the initial readiness anchor and returns live bounds", () =>
{
    var original = GameWindow();
    var ready = new TaskWindowReadiness(original.Pid, gameIdentity);
    TaskWindowCandidate Shift(int dx) => original with
    {
        ClientSize = new(1175 + dx, 737), OuterSize = new(1191 + dx, 776)
    };
    Require(ready.Observe([original], TimeSpan.Zero) == null);
    Require(ready.Observe([Shift(3)], TimeSpan.FromMilliseconds(900)) == null);
    Require(ready.Observe([Shift(6)], TimeSpan.FromSeconds(1)) == Shift(6));
    Require(ready.Observe([Shift(9)], TimeSpan.FromSeconds(1.1)) == null);
    Require(ready.Observe([Shift(9)], TimeSpan.FromSeconds(2.1)) == Shift(9));
    Require(new TaskWindowSize(1148,720).CompatibleBounds(new(1156,720)));
    Require(!new TaskWindowSize(1148,720).CompatibleBounds(new(1148,726)));
    Require(!new TaskWindowSize(2296,1440).CompatibleBounds(new(2305,1440)));
    Require(!new TaskWindowSize(1148,720).CompatibleBounds(new(0,0)));
    Require(!new TaskWindowSize(1148,720).SameNormalizedFrame(new(1157,720)));
});
Sync("backpack entry failure explains how to resume without resetting the box", () =>
{
    var text = TaskAttempt.Describe("navigation_bag_entry_missing", null);
    Require(text.Contains("背包") && text.Contains("遮挡"));
});
Sync("early Windows box titles and scaled clients reconnect without relaxing process identity", () =>
{
    foreach (var title in new[] { "造梦盒子 - By Duskeye", "造梦盒子v1.4 - By Duskeye",
        "造梦盒子v1.5 - By Duskeye", "造梦盒子v1.6 - By Duskeye", "造梦盒子v1.7 - By Duskeye",
        "造梦盒子v1.8 - By Duskeye", "造梦盒子v1.8.1 - By Duskeye", gameIdentity.Title })
    {
        var window = GameWindow() with { Identity = gameIdentity with { Title = title },
            ClientSize = new(940,590), OuterSize = new(956,629) };
        foreach (var saved in new TaskWindowIdentity?[] { null, window.Identity })
        {
            var ready = new TaskWindowReadiness(20764, saved);
            Require(ready.Observe(new[] { window with { Pid = 42 } }, TimeSpan.Zero) == null);
            Require(ready.Observe(new[] { window }, TimeSpan.FromSeconds(1)) == null);
            Require(ready.Observe(new[] { window }, TimeSpan.FromSeconds(2)) == window);
        }
        Require(window.ClientSize.SameNormalizedFrame(new(1880,1180)));
    }
});
Sync("restart ignores the logged AIR placeholder and waits for the real game HWND", () =>
{
    var ready = new TaskWindowReadiness(20764, gameIdentity);
    var splash = GameWindow(0x4209B8) with { Identity = new("Adobe AIR", gameIdentity.ClassName), ClientSize = new(900, 525) };
    Require(ready.Observe(new[] { splash }, TimeSpan.Zero) == null);
    Require(ready.Observe(new[] { splash }, TimeSpan.FromSeconds(20)) == null);
    var real = GameWindow();
    Require(ready.Observe(new[] { splash, real }, TimeSpan.FromSeconds(21)) == null);
    Require(ready.Observe(new[] { real }, TimeSpan.FromSeconds(21.9)) == null);
    Require(ready.Observe(new[] { real }, TimeSpan.FromSeconds(22)) == real);
});
Sync("matching title on another PID or class never substitutes the verified game", () =>
{
    var ready = new TaskWindowReadiness(20764, gameIdentity);
    var candidates = new[] { GameWindow(pid: 42), GameWindow() with { Identity = gameIdentity with { ClassName = "OtherClass" } },
        GameWindow() with { Visible = false }, GameWindow(0) };
    Require(ready.Observe(candidates, TimeSpan.Zero) == null);
    Require(ready.Observe(candidates, TimeSpan.FromSeconds(59)) == null);
});
Sync("two real game windows are ambiguous even when a splash also exists", () =>
{
    var ready = new TaskWindowReadiness(20764, gameIdentity);
    try { ready.Observe(new[] { GameWindow(11), GameWindow(12) }, TimeSpan.Zero); throw new Exception("Ambiguity accepted"); }
    catch (InvalidOperationException) { }
});
Sync("startup bounds and HWND replacement reset readiness instead of resizing a placeholder", () =>
{
    var ready = new TaskWindowReadiness(20764, gameIdentity);
    var real = GameWindow();
    foreach (var bad in new[] { real with { ClientSize = new(0, 0) },
        real with { OuterSize = new(900, 525) }, real with { GeometryConsistent = false } })
    {
        Require(ready.Observe(new[] { real }, TimeSpan.Zero) == null);
        Require(ready.Observe(new[] { bad }, TimeSpan.FromSeconds(1)) == null);
        Require(ready.Observe(new[] { real }, TimeSpan.FromSeconds(2)) == null);
    }
    Require(ready.Observe(Array.Empty<TaskWindowCandidate>(), TimeSpan.FromSeconds(3)) == null);
    Require(ready.Observe(new[] { real }, TimeSpan.FromSeconds(4)) == null);
    var replacement = GameWindow(0xE1653);
    Require(ready.Observe(new[] { replacement }, TimeSpan.FromSeconds(5)) == null);
    Require(ready.Observe(new[] { replacement }, TimeSpan.FromSeconds(6)) == replacement);
});
Sync("fresh launch without a saved identity accepts only a stable box main window", () =>
{
    var ready = new TaskWindowReadiness(20764, null);
    Require(ready.Observe(new[] { GameWindow() with { Identity = new("Adobe AIR", gameIdentity.ClassName) } }, TimeSpan.Zero) == null);
    Require(ready.Observe(new[] { GameWindow() }, TimeSpan.FromSeconds(1)) == null);
    Require(ready.Observe(new[] { GameWindow() }, TimeSpan.FromSeconds(2)) != null);
});
Sync("physical-pixel coordinate context is restored on success and error", () =>
{
    var contexts = new List<nint>();
    nint Set(nint context) { contexts.Add(context); return new nint(-2); }
    Require(TaskWindowCoordinates.InPhysicalPixels(Set, () => 17) == 17);
    Require(contexts.SequenceEqual(new nint[] { -4, -2 }));
    contexts.Clear();
    try { TaskWindowCoordinates.InPhysicalPixels<int>(Set, () => throw new IOException("read failed")); }
    catch (IOException) { }
    Require(contexts.SequenceEqual(new nint[] { -4, -2 }));
    var accessed = false;
    try { TaskWindowCoordinates.InPhysicalPixels(_ => 0, () => accessed = true); }
    catch (InvalidOperationException) { }
    Require(!accessed);
});
Test("exhausted in-game retries restart login and continue the same uncounted round", async () =>
{
    var confirmedRounds = 2; var runs = 0;
    var lifecycle = new FakeLifecycle();
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => Task.FromResult(++runs == 1 ? new(TaskAttemptStatus.Recoverable, "battle_retry_exhausted") : Good()),
        async (slot, _, token) =>
        {
            Require(confirmedRounds == 2 && runs == 1);
            return await TaskRecoveryPolicy.RestartAsync(lifecycle, slot, token);
        }, default);
    Require(result.Status == TaskAttemptStatus.Success && runs == 2);
    confirmedRounds++;
    Require(confirmedRounds == 3 && string.Join(",", lifecycle.Calls) == "release,kill,start,bind,resize,connect,login");
});
Test("terminal battle return failures may recover but remain bounded even in AFK", async () =>
{
    foreach (var reason in new[] { "battle_return_failed", "task_failed" })
    {
        var restarts = 0;
        var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
            _ => Task.FromResult(new TaskAttempt(TaskAttemptStatus.Recoverable, reason)),
            (_, _, _) => { restarts++; return Task.FromResult(Ready()); }, default);
        Require(restarts == 3 && result.Status == TaskAttemptStatus.Fatal);
    }
    foreach (var reason in new[] { "battle_retry_exhausted", "battle_return_failed", "task_failed" })
        Require(TaskRecoveryPolicy.ReadCheckpoint(new JsonObject { ["version"] = 1, ["run_id"] = "round",
            ["instance_id"] = "default", ["status"] = "recoverable", ["reason"] = reason }, "round", "default", false)
            .Status == TaskAttemptStatus.Recoverable);
});
Test("recovered process is published before the interrupted round resumes", async () =>
{
    var actualPid = 100; var monitoredPid = 100; var runs = 0; var refreshes = 0;
    var lifecycle = new FakeLifecycle { OnStart = _ => { actualPid = 200; return Task.CompletedTask; } };
    var result = await TaskRecoveryPolicy.RunRoundAsync(enabled,
        _ => { if (++runs == 1) return Task.FromResult(White()); Require(monitoredPid == actualPid); return Task.FromResult(Good()); },
        (slot, _, token) => TaskRecoveryPolicy.RestartAsync(lifecycle, slot, token,
            () => { Require(lifecycle.Calls.Last() == "login"); monitoredPid = actualPid; refreshes++; }), default);
    Require(result.Status == TaskAttemptStatus.Success && refreshes == 1);
    lifecycle = new FakeLifecycle { ResumeResult = TaskAttempt.Fatal("wrong_role") };
    await TaskRecoveryPolicy.RestartAsync(lifecycle, 1, default, () => throw new Exception("Failed login published"));
});
var passed = 0;
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine("PASS " + test.Name); passed++; }
    catch (Exception error) { Console.Error.WriteLine("FAIL " + test.Name + ": " + error); Environment.ExitCode = 1; }
}
Console.WriteLine($"{passed}/{tests.Count} recovery checks passed; no processes or input devices were used.");

sealed class FakeLifecycle : ITaskRestartLifecycle
{
    public List<string> Calls { get; } = new();
    public string FailAt { get; init; } = "";
    public string CancelAfter { get; init; } = "";
    public CancellationTokenSource? Cancellation { get; init; }
    public int Slot { get; private set; }
    public Func<CancellationToken, Task>? OnStart { get; init; }
    public TaskAttempt ResumeResult { get; init; } = new(TaskAttemptStatus.Ready);
    private Task Phase(string name)
    {
        Calls.Add(name);
        if (FailAt == name) throw new IOException(name + " failed");
        if (CancelAfter == name) Cancellation!.Cancel();
        return Task.CompletedTask;
    }
    public Task StopInputsAndAgentAsync(CancellationToken token) => Phase("release");
    public Task StopSelectedProcessAsync(CancellationToken token) => Phase("kill");
    public async Task StartSelectedProcessAsync(CancellationToken token)
    {
        await Phase("start");
        if (OnStart != null) await OnStart(token);
    }
    public async Task BindUniqueWindowAsync(CancellationToken token)
    {
        await Phase("bind");
        token.ThrowIfCancellationRequested();
        await Phase("resize");
    }
    public Task ReconnectAsync(CancellationToken token) => Phase("connect");
    public async Task<TaskAttempt> ResumeAsync(int slot, CancellationToken token)
    {
        Slot = slot;
        await Phase("login");
        return ResumeResult;
    }
}
