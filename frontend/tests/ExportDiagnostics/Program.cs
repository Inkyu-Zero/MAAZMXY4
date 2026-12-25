using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using MFAAvalonia.Helper;
using static MFAAvalonia.Helper.ExportDiagnostics;

internal static class Program
{
    static void Check(bool ok) { if (!ok) throw new Exception("Diagnostic export contract failed"); }

    [STAThread]
    static void Main()
    {
        var lifetime = new ClassicDesktopStyleApplicationLifetime();
        AppBuilder.Configure<TestApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithLifetime(lifetime);
        if (OperatingSystem.IsWindows())
        {
            var warned = false;
            Check(DiagnosticConsent.AskAsync(_ => warned = true).Result is null && warned);
        }
        var owner = new Window();
        lifetime.MainWindow = owner;
        owner.Show();
        foreach (var option in new[] { "同意并附加", "仅导出日志", "取消", "关闭窗口" })
        {
            var answer = OperatingSystem.IsWindows()
                ? DiagnosticConsent.AskAsync(message => throw new Exception(message))
                : DiagnosticConsent.ShowAsync(owner);
            Dispatcher.UIThread.RunJobs();
            var dialog = owner.OwnedWindows.Single();
            Check(dialog.Title!.Contains("电脑配置"));
            var buttons = dialog.GetLogicalDescendants().OfType<Button>().ToArray();
            Check(buttons.Single(b => b.IsDefault).Content?.ToString() == "仅导出日志");
            if (option == "关闭窗口") dialog.Close();
            else buttons.Single(b => Equals(b.Content, option)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            bool? expected = option switch { "同意并附加" => true, "仅导出日志" => false, _ => null };
            Check(answer.IsCompletedSuccessfully && answer.Result == expected);
        }
#if EXPORT_HOST
        if (OperatingSystem.IsWindows()) ExportHostTest.Run(owner);
#endif
        owner.Close();
        Task.Run(RunAsync).GetAwaiter().GetResult();
        Console.WriteLine("PASS consent, cancellation, no read on decline, staging, failure, event filters");
    }

    static async Task RunAsync()
    {
        var now = DateTime.UtcNow;
        Check(Filter(now, now, "Application Error", 1000, "other.exe") == null);
        Check(Filter(now, now, "Application Error", 1000, @"C:\Private\zmBox.exe") == null);
        Check(Filter(now, now, "Application Error", 1000, "MFAAvalonia.exe") != null);
        Check(Filter(now, now, "Application Hang", 1002, "zmBox.exe") != null);
        Check(Filter(now, now.AddMinutes(-16), "Display", 4101, null) == null);
        Check(Filter(now, now, "Other", 4101, null) == null);
        Check(Recent(Enumerable.Range(0, 9).Select(i => Filter(now, now.AddMinutes(-i), "Display", 4101, null)!)).Length == 5);

        var root = Directory.CreateTempSubdirectory();
        try
        {
            var count = 0;
            object Synthetic() { count++; return new { Version = "test" }; }
            Check(await TryIncludeAsync(false, root.FullName, Synthetic).ConfigureAwait(false));
            Check(count == 0 && !root.EnumerateFileSystemInfos().Any());
            Check(!await TryIncludeAsync(true, root.FullName, () => throw new IOException("private")).ConfigureAwait(false));
            Check(!root.EnumerateFileSystemInfos().Any());
            Check(await TryIncludeAsync(true, root.FullName, Synthetic).ConfigureAwait(false));
            Check(count == 1 && File.ReadAllText(Path.Combine(root.FullName, "diagnostics", "system.json")).Contains("test"));
        }
        finally { root.Delete(true); }
    }
}

internal sealed class TestApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
}
