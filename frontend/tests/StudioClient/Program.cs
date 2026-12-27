using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using MFAAvalonia.Services;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--worker")
        {
            var request = Console.ReadLine();
            if (args[1] == "eof") return 0;
            if (args[1] == "invalid") { Console.WriteLine("{invalid"); return 0; }
            var id = JsonNode.Parse(request!)!["id"]!.GetValue<long>();
            Console.WriteLine(new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = "expected validation error" }.ToJsonString());
            request = Console.ReadLine();
            if (request != null && JsonNode.Parse(request)?["id"] is JsonNode next)
                Console.WriteLine(new JsonObject { ["id"] = next.DeepClone(), ["ok"] = true, ["result"] = new JsonObject() }.ToJsonString());
            Console.ReadLine();
            if (args[1] == "slow-cleanup") await Task.Delay(2800);
            return 0;
        }
        using (var old = new ScriptStudioClient(Path.GetTempPath()))
        using (var current = new ScriptStudioClient(Path.GetTempPath()))
        {
            ScriptStudioGuard.IntroductionActive = true;
            try
            {
                ScriptStudioGuard.ThrowIfCapturing();
                throw new Exception("Task start permitted during mandatory introduction");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("新手引导")) { }
            finally { ScriptStudioGuard.IntroductionActive = false; }
            ScriptStudioGuard.ThrowIfCapturing();
            Console.WriteLine("PASS introduction guard releases after completion");
            var previous = ScriptStudioGuard.BeginCapture(old);
            previous.Dispose();
            using (var nextTake = ScriptStudioGuard.BeginCapture(old))
            {
                previous.Dispose();
                if (!ScriptStudioGuard.IsCapturing) throw new Exception("An old page released the next take");
            }
            using var active = ScriptStudioGuard.BeginCapture(current);
            old.Dispose();
            ScriptStudioGuard.Disconnect(old);
            if (!ScriptStudioGuard.IsCapturing) throw new Exception("Old process exit released another worker");
            try { ScriptStudioGuard.BeginCapture(current); throw new Exception("Concurrent recording allowed"); }
            catch (InvalidOperationException) { }
            current.Dispose();
            if (ScriptStudioGuard.IsCapturing) throw new Exception("Disposing actual owner failed");
            Console.WriteLine("PASS recording ownership across delayed callbacks and disposal");
        }
        var failed = 0;
        foreach (var mode in new[] { "eof", "invalid", "application-error", "slow-cleanup" })
        {
            try
            {
                var info = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
                    info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                info.ArgumentList.Add("--worker"); info.ArgumentList.Add(mode);
                using var worker = Process.Start(info)!;
                using var client = new ScriptStudioClient(Path.GetTempPath(), shutdownTimeoutMs: mode == "slow-cleanup" ? 10000 : 2500);
                typeof(ScriptStudioClient).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, worker);
                using var owner = ScriptStudioGuard.BeginCapture(client);
                Exception? caught = null;
                try { await client.CallAsync("capture_status"); }
                catch (Exception error) { caught = error; }
                Console.WriteLine($"TRACE mode={mode} error={caught?.GetType().Name} disconnected={client.IsDisconnected} capturing={ScriptStudioGuard.IsCapturing}");
                if (caught == null) throw new Exception("Expected worker error");
                if (mode is "application-error" or "slow-cleanup")
                {
                    if (client.IsDisconnected) throw new Exception("Validation must not destroy the session");
                    await client.CallAsync("list");
                    if (mode == "slow-cleanup")
                    {
                        using var observer = Process.GetProcessById(worker.Id);
                        _ = observer.Handle; // Retain the actual process after client disposal.
                        client.Dispose();
                        observer.WaitForExit();
                        if (observer.ExitCode != 0) throw new Exception("Owned cleanup was killed before completion");
                    }
                }
                else
                {
                    if (!client.IsDisconnected || ScriptStudioGuard.IsCapturing) throw new Exception("Broken transport must disconnect and release capture");
                    try { await client.CallAsync("list"); throw new Exception("Must not silently restart an empty session"); }
                    catch (IOException) { }
                }
                Console.WriteLine("PASS " + mode);
            }
            catch (Exception error) { failed++; Console.WriteLine("FAIL " + mode + ": " + error.Message); }
        }
        return failed == 0 ? 0 : 1;
    }
}

namespace MFAAvalonia.Extensions.MaaFW
{
    public sealed class MaaProcessor
    {
        public static List<MaaProcessor> Processors { get; } = new();
        public bool IsTaskRunActive { get; set; }
    }
}
