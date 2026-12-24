using System;
using System.Collections.Generic;
using System.IO;
using MFAAvalonia.Helper;
using static MFAAvalonia.Configuration.ConfigurationFiles;

namespace MFAAvalonia.Configuration;

public partial class MFAConfiguration
{
    private readonly object _storageGate = new();
    private bool _blocked, _persisted;
    public string? PersistenceError { get; private set; }

    internal MFAConfiguration LoadStored()
    {
        lock (_storageGate)
        {
            try
            {
                var raw = ReadExisting(LocalFile(FileName));
                Config = Parse(raw);
                _persisted = raw != null;
                _blocked = false;
                PersistenceError = null;
            }
            catch (Exception error) when (StorageFailure(error))
            {
                _blocked = true;
                ReportStorageFailure("配置无法读取，已保留原文件并暂停自动写入。", error);
            }
            return this;
        }
    }

    private void ReportStorageFailure(string message, Exception error)
    {
        if (message == PersistenceError) return;
        PersistenceError = message;
        LoggerHelper.Error(message + $" ({error.GetType().Name})");
    }

    public void SetValue(string key, object? value)
    {
        if (value == null) return;
        try { SaveFields(new() { [key] = value }); }
        catch (Exception error) when (StorageFailure(error))
        {
            ReportStorageFailure("配置未能保存，请检查文件占用或重新载入配置。", error);
        }
    }

    // The host uses the dictionary identity as its UI scope. Preserve it across successful saves.
    internal void SaveFields(Dictionary<string, object> updates, IEnumerable<string>? removals = null)
    {
        lock (_storageGate)
        {
            if (_blocked) throw new IOException("读取配置失败，已暂停写入。");
            var serializer = Serializer();
            var modified = new Dictionary<string, object>();
            foreach (var (key, value) in updates) modified[key] = Freeze(value, serializer);
            var deleted = removals == null ? new List<string>() : new List<string>(removals);
            Update(LocalFile(FileName), current =>
            {
                bool changed = false;
                foreach (var (key, value) in modified)
                {
                    if (SameEntry(current, modified, key)) continue;
                    if (!SameEntry(current, Config, key)) throw new IOException("配置已变化，请重新读取。");
                    current[key] = value;
                    changed = true;
                }
                foreach (var key in deleted)
                {
                    if (!current.ContainsKey(key)) continue;
                    if (!SameEntry(current, Config, key)) throw new IOException("配置已变化，未移除字段。");
                    changed |= current.Remove(key);
                }
                return changed;
            }, requireExisting: _persisted);
            foreach (var (key, value) in modified) Config[key] = value;
            foreach (var key in deleted) Config.Remove(key);
            _persisted |= modified.Count != 0;
            PersistenceError = null;
        }
    }
}
