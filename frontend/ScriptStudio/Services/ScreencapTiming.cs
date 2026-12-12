using System;
using System.Threading;

namespace MFAAvalonia.Services;

/// <summary>Only timings are reusable. The cache never owns a frame or queues input.</summary>
internal sealed class ScreencapTiming
{
    internal readonly record struct Target(nint Window, int Pid, int Width, int Height, string Mode);
    internal sealed record Sample(long FirstMs, long NextMs, bool FirstOk, bool NextOk)
    {
        public bool Valid => FirstOk && NextOk;
        public string Explain(bool reused)
        {
            var lead = reused ? "复用近期测速" : "截图测速";
            var times = $"首帧 {FirstMs} ms{(FirstOk ? "" : "（失败）")}，后续帧 {NextMs} ms{(NextOk ? "" : "（失败）")}";
            if (!Valid) return $"warn: {lead} · {times}。请还原窗口并查看实时预览，持续缺帧可重新连接。";
            if (NextMs >= 400) return $"warn: {lead} · {times}。后续截图仍较慢，可关闭多余的盒子窗口或降低系统负载。";
            if (FirstMs >= 400) return $"{lead} · {times}。首帧等待较长，后续截图已恢复。";
            return $"{lead} · {times}。";
        }
    }

    private sealed record Measurement(WeakReference<object> Controller, Target Target, long Time, Sample Sample);
    private Measurement? _last;
    private const int ReuseMs = 60_000;

    public (Sample Result, bool Reused) Measure(object controller, Target? target, Func<bool> capture,
        CancellationToken token, Func<long>? clock = null)
    {
        token.ThrowIfCancellationRequested();
        clock ??= static () => Environment.TickCount64;
        var now = clock();
        var last = Volatile.Read(ref _last);
        if (last != null && target == last.Target && now - last.Time is >= 0 and < ReuseMs
            && last.Controller.TryGetTarget(out var previous) && ReferenceEquals(previous, controller))
            return (last.Sample, true);

        Volatile.Write(ref _last, null);
        var first = capture();
        var middle = clock();
        token.ThrowIfCancellationRequested();
        var second = capture();
        var end = clock();
        token.ThrowIfCancellationRequested();
        var sample = new Sample(middle - now, end - middle, first, second);
        if (sample.Valid && target is { } key)
            Volatile.Write(ref _last, new Measurement(new(controller), key, end, sample));
        return (sample, false);
    }
}
