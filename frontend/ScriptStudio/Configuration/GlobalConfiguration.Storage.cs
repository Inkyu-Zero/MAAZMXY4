using System;
using System.Collections.Generic;
using System.IO;
using MFAAvalonia.Services;

namespace MFAAvalonia.Configuration;

public static partial class GlobalConfiguration
{
    private static string SafeConfigPath() => PersonalTransfer.Safe(
        Path.GetDirectoryName(ConfigFilePath)!, Path.GetFileName(ConfigFilePath));

    private static void ChangeSettings(Func<Dictionary<string, object>, bool> edit)
    {
        lock (_fileLock)
        {
            try { ConfigurationFiles.Update(SafeConfigPath(), edit); }
            catch (Exception error) when (ConfigurationFiles.StorageFailure(error))
            {
                ReportFileAccessError(error);
            }
        }
    }

    public static void SetValue(string key, string value) => ChangeSettings(current =>
    {
        if (current.TryGetValue(key, out var previous) && Equals(previous, value)) return false;
        current[key] = value;
        return true;
    });

    internal static void SetValues(Dictionary<string, string> values) => ChangeSettings(current =>
    {
        bool changed = false;
        foreach (var (key, value) in values)
        {
            if (current.TryGetValue(key, out var previous) && Equals(previous, value)) continue;
            current[key] = value;
            changed = true;
        }
        return changed;
    });

    public static void RemoveValues(IEnumerable<string> keys) => ChangeSettings(current =>
    {
        bool changed = false;
        foreach (var key in keys) changed |= current.Remove(key);
        return changed;
    });
}
