#if EXPORT_HOST
// Link the prepared FileLogExporter, never WindowsDiagnostics or the user's data root.
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MFAAvalonia.Helper;
using System.IO.Compression;
using System.Reflection;

internal static class ExportHostTest
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run(Window owner)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            AppPaths.DataRoot = root.FullName;
            var logs = root.CreateSubdirectory("logs");
            File.WriteAllText(Path.Combine(logs.FullName, "gui.log"), "sample");
            var maze = root.CreateSubdirectory("debug/maze");
            File.WriteAllText(Path.Combine(maze.FullName, "maze.log"), "sample");
            var picker = DispatchProxy.Create<IStorageProvider, Stub>();
            var stub = (Stub)(object)picker;
            var output = Path.Combine(root.FullName, "test.zip");
            var file = DispatchProxy.Create<IStorageFile, Stub>();
            ((Stub)(object)file).Handle = name => name switch
            {
                "get_Path" => new Uri(output),
                "get_Name" => "test.zip",
                "OpenWriteAsync" => Task.FromResult<Stream>(File.Create(output)),
                _ => throw new NotSupportedException(name)
            };
            var calls = 0;
            var cancelSave = false;
            stub.Handle = name =>
            {
                Require(name == "SaveFilePickerAsync", name);
                calls++;
                return Task.FromResult<IStorageFile?>(cancelSave ? null : file);
            };
            ExportLogResult Finish(Task<ExportLogResult> task)
            {
                var end = DateTime.UtcNow.AddSeconds(10);
                while (!task.IsCompleted && DateTime.UtcNow < end)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(1);
                }
                Require(task.IsCompleted, "Export did not finish");
                return task.GetAwaiter().GetResult();
            }
            // About page: ask before the save picker, even with no pending choice.
            var cancelled = FileLogExporter.CompressRecentLogs(picker);
            Dispatcher.UIThread.RunJobs();
            Require(calls == 0 && WindowsDiagnostics.Reads == 0, "Picker or collection before consent");
            owner.OwnedWindows.Single().Close();
            Require(Finish(cancelled) == ExportLogResult.Cancelled && calls == 0, "Close must cancel");
            var plain = FileLogExporter.CompressRecentLogs(picker);
            Dispatcher.UIThread.RunJobs();
            var dialog = owner.OwnedWindows.Single();
            dialog.GetLogicalDescendants().OfType<Button>().Single(b => b.IsDefault)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(Finish(plain) == ExportLogResult.Success && WindowsDiagnostics.Reads == 0, "Default reads data");
            using (var zip = ZipFile.OpenRead(output))
                Require(zip.GetEntry("diagnostics/system.json") == null, "Default included system metadata");
            // Task page: consume the explicit choice once, without a second prompt.
            cancelSave = true;
            var options = new ExportLogPackageOptions { DiagnosticChoice = true };
            Require(Finish(FileLogExporter.CompressRecentLogs(picker, options)) == ExportLogResult.Cancelled
                    && WindowsDiagnostics.Reads == 0, "Cancel picker must not collect");
            cancelSave = false;
            Require(Finish(FileLogExporter.CompressRecentLogs(picker, options)) == ExportLogResult.Success
                    && WindowsDiagnostics.Reads == 1, "Consent was not honored");
            using (var zip = ZipFile.OpenRead(output))
            {
                Require(zip.GetEntry("debug/maze/maze.log") != null, "Missing maze log");
                using var reader = new StreamReader(zip.GetEntry("diagnostics/system.json")!.Open());
                Require(reader.ReadToEnd().Contains("synthetic"), "Missing synthetic metadata");
            }
            // A large synthetic PNG forces splitting. The first volume must carry the summary.
            using (var image = File.Create(Path.Combine(maze.FullName, "large.png"))) image.SetLength(24_000_000);
            Require(Finish(FileLogExporter.CompressRecentLogs(picker, options)) == ExportLogResult.Success,
                    "Split export failed");
            using var first = ZipFile.OpenRead(Path.Combine(root.FullName, "test-part01.zip"));
            Require(first.GetEntry("diagnostics/system.json") != null, "Missing metadata in first volume");
            Console.WriteLine("PASS prepared exporter, prompt before picker, cancellation, opt-in, maze log, first volume");
        }
        finally { root.Delete(true); }
    }

    public class Stub : DispatchProxy
    {
        public Func<string, object> Handle = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handle(targetMethod!.Name);
    }
}

namespace MFAAvalonia.Extensions.MaaFW { }
namespace MFAAvalonia.Extensions
{
    internal static class Language
    {
        internal static string ToLocalization(this LangKeys key) => key.ToString();
    }
}
namespace MFAAvalonia.Helper
{
    internal static class AppPaths { internal static string DataRoot = ""; }
    internal static class Instances { internal static readonly Root RootViewModel = new(); }
    internal sealed class Root { internal bool IsRunning => false; }
    internal static class WindowsDiagnostics
    {
        internal static int Reads;
        internal static object Collect(string root) { Reads++; return new { Version = "synthetic" }; }
    }
    internal enum LangKeys
    {
        ExportLog, ExportLogInProgress, Warning, StopTaskBeforeExportLog, ExportLogFailed,
        ExportLogNoEligibleFiles, ExportLogSuccess
    }
    internal static class ToastHelper
    {
        public static void Warn(string title, string message) { }
        public static void Error(string title, string message) { }
        public static void Success(string title, string message) { }
        public static void Info(string title, string message) { }
    }
    internal static class LoggerHelper
    {
        public static void Error(string message, Exception? error = null) => Console.Error.WriteLine(message);
        public static void Warning(string message) => Console.Error.WriteLine(message);
        public static void Info(string message) { }
    }
}
#endif
