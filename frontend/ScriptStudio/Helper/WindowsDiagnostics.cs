using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace MFAAvalonia.Helper;

[SupportedOSPlatform("windows")]
internal static class WindowsDiagnostics
{
    private static void Query(string query, Action<ManagementBaseObject> read)
    {
        using var search = new ManagementObjectSearcher(new ManagementScope("root\\CIMV2"), new ObjectQuery(query),
            new System.Management.EnumerationOptions { ReturnImmediately = true, Rewindable = false, Timeout = TimeSpan.FromSeconds(2) });
        using var rows = search.Get();
        int count = 0;
        foreach (ManagementBaseObject row in rows)
        {
            using (row) read(row);
            if (++count >= 32) break;
        }
    }

    private static string? VersionAt(string root)
    {
        using var stream = File.OpenRead(Path.Combine(root, "interface.json"));
        using var json = JsonDocument.Parse(stream);
        return json.RootElement.TryGetProperty("version", out var field) &&
               Version.TryParse(field.GetString()?.Split('-')[0], out var value) ? value.ToString() : null;
    }

    internal static object Collect(string root)
    {
        var now = DateTime.UtcNow;
        var report = new Dictionary<string, object?>();
        var unavailable = new List<string>();
        void Section(string name, Func<object?> collect)
        {
            try { report[name] = collect(); }
            catch (Exception ex) { unavailable.Add(name + ": " + ex.GetType().Name); }
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var program = AppContext.BaseDirectory;
        report["Windows"] = new
        {
            Directory = windows, Version = Environment.OSVersion.Version.ToString(),
            Architecture = RuntimeInformation.OSArchitecture.ToString()
        };
        report["Installation"] = new
        {
            Drive = LocalDrive(program), DataDrive = LocalDrive(root),
            Runtime = Environment.Version.ToString(),
            Agent = File.Exists(Path.Combine(root, "agent", "main.py")),
            Python = File.Exists(Path.Combine(root, "runtimes", "python", "python.exe")),
            Pipeline = Directory.Exists(Path.Combine(root, "resource", "base", "pipeline")),
            Box = File.Exists(Path.Combine(root, "造梦盒子", "zmBox.exe")),
            Framework = File.Exists(Path.Combine(program, "runtimes", "win-x64", "native", "MaaFramework.dll"))
        };
        Section("ResourceVersion", () => VersionAt(root));
        Section("Disk", () => new[] { LocalDrive(windows), LocalDrive(program), LocalDrive(root) }
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(d => new DriveInfo(d)).Where(d => d.DriveType == DriveType.Fixed)
            .Select(d => new { Drive = d.Name, FreeGiB = d.AvailableFreeSpace >> 30 }).ToArray());

        Section("Processor", () =>
        {
            var processors = new List<object>();
            Query("SELECT Name,NumberOfCores,NumberOfLogicalProcessors FROM Win32_Processor",
                r => processors.Add(new { Model = r["Name"], Cores = r["NumberOfCores"], Threads = r["NumberOfLogicalProcessors"] }));
            return processors;
        });
        Section("MemoryMiB", () =>
        {
            ulong? memory = null;
            Query("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", r => memory = Convert.ToUInt64(r["TotalPhysicalMemory"]) >> 20);
            return memory;
        });
        Section("Graphics", () =>
        {
            var cards = new List<object>();
            Query("SELECT Name,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution FROM Win32_VideoController",
                r => cards.Add(new { Model = r["Name"], Driver = r["DriverVersion"],
                    Width = r["CurrentHorizontalResolution"], Height = r["CurrentVerticalResolution"] }));
            return cards;
        });

        var events = new List<ExportDiagnostics.Incident>();
        var since = ManagementDateTimeConverter.ToDmtfDateTime(now.AddMinutes(-15));
        void ReadEvents(string where, bool application)
        {
            var fields = application ? "TimeGenerated,SourceName,EventCode,InsertionStrings" : "TimeGenerated,SourceName,EventCode";
            Query($"SELECT {fields} FROM Win32_NTLogEvent WHERE TimeGenerated >= '{since}' AND {where}", row =>
            {
                var time = ManagementDateTimeConverter.ToDateTime((string)row["TimeGenerated"]).ToUniversalTime();
                var name = application ? (row["InsertionStrings"] as string[])?.FirstOrDefault() : null;
                var item = ExportDiagnostics.Filter(now, time, (string)row["SourceName"], Convert.ToInt32(row["EventCode"]), name);
                if (item != null) events.Add(item);
            });
        }
        Section("ApplicationEventsAvailable", () =>
        {
            ReadEvents("Logfile='Application' AND ((SourceName='Application Error' AND EventCode=1000) OR (SourceName='Application Hang' AND EventCode=1002))", true);
            return true;
        });
        Section("DisplayEventsAvailable", () =>
        {
            ReadEvents("Logfile='System' AND SourceName='Display' AND EventCode=4101", false);
            return true;
        });
        report["Events"] = ExportDiagnostics.Recent(events);
        report["Unavailable"] = unavailable;
        return report;
    }

    private static string? LocalDrive(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' ? path[..3] : null;
}
