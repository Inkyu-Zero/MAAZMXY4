using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MFAAvalonia.Helper;

internal static class ExportDiagnostics
{
    internal record Incident(DateTime Utc, string Source, int EventId);

    internal static Incident? Filter(DateTime now, DateTime time, string provider, int id, string? app)
    {
        if (time > now || time < now.AddMinutes(-15)) return null;
        if (provider == "Display" && id == 4101) return new(time, "Display", id);
        if ((provider, id) is not (("Application Error", 1000) or ("Application Hang", 1002))) return null;
        string[] allowed = ["MFAAvalonia.exe", "MAA造梦西游4.exe", "zmBox.exe"];
        var name = allowed.FirstOrDefault(x => string.Equals(x, app, StringComparison.OrdinalIgnoreCase));
        return name == null ? null : new(time, name, id);
    }

    internal static Incident[] Recent(IEnumerable<Incident> incidents) =>
        incidents.OrderByDescending(x => x.Utc).Take(5).ToArray();

    internal static async Task<bool> TryIncludeAsync(bool consent, string staging, Func<object> collect)
    {
        if (!consent) return true;
        try
        {
            var data = await Task.Run(collect).WaitAsync(TimeSpan.FromSeconds(10));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions { WriteIndented = true });
            var folder = Directory.CreateDirectory(Path.Combine(staging, "diagnostics"));
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "system.json"), bytes);
            return true;
        }
        catch (Exception ex)
        {
            // WMI exceptions can contain identifiers or paths. Keep those out of the log.
            System.Diagnostics.Trace.TraceWarning("Optional diagnostics failed: " + ex.GetType().Name);
            return false;
        }
    }
}
