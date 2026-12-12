using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MFAAvalonia.Helper;
using MFAAvalonia.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static MFAAvalonia.Configuration.ConfigurationFiles;

namespace MFAAvalonia.Configuration;

/// <summary>Only publish immutable snapshots. A failed read is never a new, empty instance.</summary>
public sealed partial class InstanceConfiguration
{
    private readonly object _writeGate = new();
    private byte[]? _revision;
    private bool _foreignEdits;
    private string? _loadFailure;
    public string? PersistenceError { get; private set; }

    private const string Unreadable = "无法读取实例配置，已暂停保存。请检查文件占用和权限，解除占用后重新加载实例。";
    private const string Damaged = "实例配置内容损坏，已暂停保存。请保留原文件，从备份恢复后重新加载实例。";
    private const string Conflict = "实例配置已在其他位置修改，未保存本次更改。请保留草稿，重新加载实例后再试。";
    private const string NotWritten = "实例配置未能保存，原设置仍然生效。请检查文件占用、写入权限和可用空间后重试。";

    private string StoragePath()
    {
        if (string.IsNullOrWhiteSpace(_instanceId) || _instanceId.IndexOfAny(new[] { '/', '\\' }) >= 0)
            throw new InvalidDataException("实例标识无效。");
        return PersonalTransfer.Safe(InstancesDir, _instanceId + ".json");
    }

    private void ReportError(string message, Exception? error = null)
    {
        if (PersistenceError == message) return;
        PersistenceError = message;
        // Never put serialized values, account names or full file paths in a public diagnostic.
        LoggerHelper.Error(message + (error == null ? "" : $" ({error.GetType().Name})"));
    }

    public void ReloadFromDisk()
    {
        lock (_writeGate)
        {
            if (_isDeleted) return;
            try
            {
                var path = StoragePath();
                Directory.CreateDirectory(InstancesDir);
                var raw = ReadExisting(path);
                var loaded = Parse(raw);
                _revision = Revision(raw);
                _foreignEdits = false;
                _config = loaded;
                _loadFailure = PersistenceError = null;
            }
            catch (Exception error) when (StorageFailure(error))
            {
                _loadFailure = BadFormat(error) ? Damaged : Unreadable;
                ReportError(_loadFailure, error);
            }
        }
    }

    // Do not let the host's normal "unknown option -> default" fallback turn
    // an unreadable queue/history into an automatic reset on load.
    internal bool TryReadQueue<T>(string key, out List<T> values)
    {
        lock (_writeGate)
        {
            values = [];
            if (_loadFailure != null || _isDeleted) return false;
            try
            {
                if (!_config.TryGetValue(key, out var raw))
                {
                    values = GetValue(key, new List<T>());
                    return true;
                }
                if (raw is JArray list && list.All(row => row.Type ==
                    (typeof(T) == typeof(string) ? JTokenType.String : JTokenType.Object)))
                {
                    var rows = list.ToObject<List<T>>(JsonSerializer.Create(DeserializeSettings));
                    if (rows != null && rows.All(row => row != null))
                    {
                        values = rows;
                        return true;
                    }
                }
                throw new InvalidDataException("Invalid queue data");
            }
            catch (Exception error) when (StorageFailure(error) || error is FormatException or OverflowException)
            {
                _loadFailure = "任务列表或历史记录格式异常，已保留原配置。请从备份恢复后重新加载实例。";
                ReportError(_loadFailure, error);
                return false;
            }
        }
    }

    // Explicit user actions need a failure result. Older background setters still log and return.
    public void SetValueChecked(string key, object value)
    {
        if (!TrySave(new() { [key] = value }, out var error)) throw new IOException(error);
    }

    internal bool TrySave(Dictionary<string, object> changes, out string message, string? remove = null, bool createOnly = false)
    {
        lock (_writeGate)
        {
            if (_isDeleted || _loadFailure != null)
            {
                message = _loadFailure ?? "实例已删除，不能继续保存。";
                return false;
            }
            try
            {
                var serializer = Serializer();
                var updates = new Dictionary<string, object>(changes.Count);
                foreach (var (key, value) in changes) updates[key] = Freeze(value, serializer);
                var path = StoragePath();
                message = WithWriter(path, () => Commit(path, updates, remove, createOnly));
                if (message.Length == 0)
                {
                    PersistenceError = null;
                    return true;
                }
                ReportError(message);
            }
            catch (Exception error) when (StorageFailure(error))
            {
                message = BadFormat(error) ? Damaged : NotWritten;
                ReportError(message, error);
            }
            return false;
        }
    }

    private string Commit(string path, Dictionary<string, object> updates, string? remove, bool createOnly)
    {
        var raw = ReadExisting(path);
        if (createOnly && raw != null || raw == null && _revision != null) return Conflict;
        var revision = Revision(raw);
        var fresh = !_foreignEdits && Same(_revision, revision);
        var disk = fresh ? _config : Parse(raw);
        var next = new Dictionary<string, object>(disk);
        bool changed = raw == null && createOnly;
        foreach (var (key, value) in updates)
        {
            if (SameEntry(updates, disk, key)) continue;
            if (!fresh && !SameEntry(_config, disk, key)) return Conflict;
            next[key] = value;
            changed = true;
        }
        if (remove != null && next.Remove(remove))
        {
            if (!fresh && !SameEntry(_config, disk, remove)) return Conflict;
            changed = true;
        }
        if (changed)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(next, Formatting.Indented));
            Publish(path, bytes, revision);
            revision = Revision(bytes);
        }
        _revision = revision;
        if (fresh) _config = next;
        else
        {
            // A disjoint merge is not a reload of the UI. Do not advance the expected
            // values of controls the other writer changed, even on later commits.
            var visible = new Dictionary<string, object>(_config);
            foreach (var (key, value) in updates) visible[key] = value;
            if (remove != null) visible.Remove(remove);
            _config = visible;
            _foreignEdits = true;
        }
        return "";
    }

    internal List<string> ImportMissing(Dictionary<string, object> source)
    {
        lock (_writeGate)
        {
            if (_loadFailure != null || _isDeleted) throw new IOException(_loadFailure ?? Conflict);
            var delta = source.Where(pair => !_config.ContainsKey(pair.Key)).ToDictionary(p => p.Key, p => p.Value);
            if (delta.Count != 0 && !TrySave(delta, out var error)) throw new IOException(error);
            return delta.Keys.ToList();
        }
    }

    public bool TryCopyToNewInstance(string id, out string error, Dictionary<string, object>? overrides = null)
    {
        try
        {
            var data = CopyFields();
            data.Remove(ConfigurationKeys.InstancePresetKey);
            if (overrides != null)
                foreach (var (key, value) in overrides) data[key] = value;
            CreateCopy(id, data);
            error = "";
            return true;
        }
        catch (Exception failure) when (StorageFailure(failure))
        {
            error = "实例配置已变化或无法读写。请先保存原实例，检查文件占用后再试。";
            LoggerHelper.Error(error);
            return false;
        }
    }

    internal Dictionary<string, object> CopyFields()
    {
        lock (_writeGate)
        {
            if (_loadFailure != null || _isDeleted || PersistenceError != null || _foreignEdits)
                throw new IOException(PersistenceError ?? Conflict);
            if (!Same(_revision, Revision(ReadExisting(StoragePath())))) throw new IOException(Conflict);
            var data = new Dictionary<string, object>(_config);
            data.Remove(ConfigurationKeys.InstanceName);
            return data;
        }
    }

    public void CopyToNewInstance(string targetInstanceId) => CreateCopy(targetInstanceId, CopyFields());

    private static void CreateCopy(string targetInstanceId, Dictionary<string, object> data)
    {
        var target = new InstanceConfiguration(targetInstanceId);
        if (!target.TrySave(data, out var error, createOnly: true)) throw new IOException(error);
    }

    public void DeleteConfigFile() => TryDeleteConfigFile();

    internal bool TryDeleteConfigFile()
    {
        lock (_writeGate)
        {
            if (_isDeleted) return true;
            try
            {
                var path = StoragePath();
                return WithWriter(path, () =>
                {
                    var current = ReadExisting(path);
                    if (_loadFailure != null || _foreignEdits || current != null && !Same(_revision, Revision(current)))
                        throw new IOException(Conflict);
                    File.Delete(path);
                    _isDeleted = true;
                    return true;
                });
            }
            catch (Exception error) when (StorageFailure(error))
            {
                ReportError("配置已变化或无法访问，未删除该实例文件。", error);
                return false;
            }
        }
    }
}
