using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;

namespace MFAAvalonia.Helper;

internal static class DiagnosticConsent
{
    internal static async Task<bool?> AskAsync(Action<string> warn)
    {
        if (!OperatingSystem.IsWindows()) return false;

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            { MainWindow: { IsVisible: true } owner })
        {
            warn("无法显示电脑配置确认窗口，请先显示小助手主窗口再导出。");
            return null;
        }
        try
        {
            return await ShowAsync(owner);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Diagnostic prompt failed: " + ex.GetType().Name);
            warn("无法显示电脑配置确认窗口，已取消本次导出。");
            return null;
        }
    }

    internal static Task<bool?> ShowAsync(Window owner)
    {
        var dialog = new Window
        {
            Title = "导出日志 · 电脑配置", Width = 490, CanResize = false,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var plain = new Button { Content = "仅导出日志", IsDefault = true };
        var consent = new Button { Content = "同意并附加", Classes = { "Flat" } };
        var cancel = new Button { Content = "取消", IsCancel = true };
        plain.Click += (_, _) => dialog.Close(false);
        consent.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Opened += (_, _) => plain.Focus();
        static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22), Spacing = 12,
            Children =
            {
                new TextBlock { Text = "是否在日志中附加电脑配置？", FontWeight = FontWeight.SemiBold, FontSize = 18 },
                Line("仅本次同意并确认保存后读取以下信息，帮助排查安装、闪退和画面异常。"),
                Line("• Windows 版本、架构和系统目录，小助手所在盘、版本及关键组件是否存在。"),
                Line("• CPU、内存容量、显卡及驱动、屏幕分辨率、系统盘和安装盘可用空间。"),
                Line("• 最近 15 分钟内小助手、盒子崩溃或卡死及显示驱动重置事件，最多 5 条，仅含时间、程序或来源和事件编号。"),
                Line("摘要保存在压缩包的 diagnostics/system.json 中，不含用户名、序列号或事件正文。日志和截图可能含个人信息，请检查后再分享。压缩包只保存到本地，不自动上传。"),
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 6, 0, 0), Spacing = 8, Children = { cancel, plain, consent } }
            }
        };
        return dialog.ShowDialog<bool?>(owner);
    }
}
