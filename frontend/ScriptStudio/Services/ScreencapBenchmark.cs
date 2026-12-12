using System;
using System.Runtime.CompilerServices;
using System.Threading;
using MaaFramework.Binding;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;

namespace MFAAvalonia.Services;

public static class ScreencapBenchmark
{
    private static readonly ConditionalWeakTable<MaaProcessor, ScreencapTiming> Sessions = new();

    // Detaching the session also prevents a late measurement from repopulating it.
    public static void Invalidate(MaaProcessor owner) => Sessions.Remove(owner);

    public static void Measure(MaaProcessor owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (owner.IsInputOnlyPlayback) return;
        var session = Sessions.GetValue(owner, static _ => new());
        var controller = owner.MaaTasker?.Controller;
        if (controller == null)
        {
            Invalidate(owner);
            owner.AddLog("warn: 当前还没有可用的截图连接，请检查所选窗口。");
            return;
        }
        var mode = owner.ScreenshotType();
        ScreencapTiming.Target? target = null;
        if (OperatingSystem.IsWindows() && owner.IsMainControllerConnected()
            && owner.ViewModel?.CurrentDevice is DesktopWindowInfo device && device.Handle != 0
            && device.Handle == owner.Config.DesktopWindow.HWnd)
        {
            var window = TaskRecovery.ReadWindow(device.Handle);
            if (window.Pid > 0 && window.Visible && window.HasUsableBounds)
                target = new(device.Handle, window.Pid, window.ClientSize.Width, window.ClientSize.Height, mode);
        }
        var (sample, reused) = session.Measure(controller, target,
            () => controller.Screencap().Wait() == MaaJobStatus.Succeeded, token);
        owner.AddLog($"{sample.Explain(reused)}（{mode}）");
    }
}
