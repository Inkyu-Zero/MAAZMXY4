using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;

namespace MFAAvalonia.ViewModels.Pages;

public partial class TaskQueueViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQueueSaveError))]
    private string _queueSaveError = "";
    public bool HasQueueSaveError => !string.IsNullOrEmpty(QueueSaveError);
    private bool _saveOptions, _saveController;
    private List<string>? _pendingTaskKeys;
    private string? _pendingPreset;
    private bool _changePreset;

    internal void QueueLoadFailed(List<string>? history = null)
    {
        _pendingTaskKeys ??= history;
        QueueSaveError = Processor.InstanceConfiguration.PersistenceError ?? "任务列表未能读取，请重新加载实例。";
    }

    private void SetQueueChecked(bool value)
    {
        bool changed = false;
        foreach (var row in TaskItemViewModels)
            changed |= row.UpdateCheck(value);
        if (!ConfigurationManager.IsSwitching && (changed || HasQueueSaveError)) SaveQueueChanges();
    }

    [RelayCommand]
    private void RetryQueueSave() => SaveQueueChanges();

    internal bool SaveQueueChanges(bool includeOptions = false, bool includeController = false)
    {
        _saveOptions |= includeOptions;
        _saveController |= includeController;
        var changes = new Dictionary<string, object>
        {
            [ConfigurationKeys.TaskItems] = TaskItemViewModels.Where(row => !row.IsResourceOptionItem)
                .Select(row => row.InterfaceItem).ToList()
        };
        if (_pendingTaskKeys != null) changes[ConfigurationKeys.CurrentTasks] = _pendingTaskKeys;
        if (_changePreset && _pendingPreset != null) changes[ConfigurationKeys.InstancePresetKey] = _pendingPreset;
        if (_saveController)
        {
            changes[ConfigurationKeys.CurrentController] = CurrentController;
            changes[ConfigurationKeys.CurrentControllerName] = GetCurrentControllerName() ?? "";
            if (!string.IsNullOrWhiteSpace(CurrentResource)) changes[ConfigurationKeys.Resource] = CurrentResource;
        }
        if (_saveOptions) CollectResourceSettings(changes);

        bool ok = Processor.InstanceConfiguration.TrySave(changes, out var error,
            remove: _changePreset && _pendingPreset == null ? ConfigurationKeys.InstancePresetKey : null);
        if (ok)
        {
            _saveOptions = _saveController = _changePreset = false;
            _pendingTaskKeys = null;
            _pendingPreset = null;
        }
        QueueSaveError = ok ? "" : "队列更改未保存。" + error;
        return ok;
    }

    internal bool SaveQueueDeletion(string key)
    {
        _pendingTaskKeys ??= Processor.InstanceConfiguration.GetValue(ConfigurationKeys.CurrentTasks, new List<string>())?.ToList() ?? [];
        if (!_pendingTaskKeys.Contains(key)) _pendingTaskKeys.Add(key);
        return SaveQueueChanges();
    }

    private void SaveQueuePreset(List<string> keys, string? name)
    {
        _pendingTaskKeys = keys;
        _changePreset = true;
        _pendingPreset = string.IsNullOrWhiteSpace(name) ? null : name;
        SaveQueueChanges();
    }

    private void CollectResourceSettings(Dictionary<string, object> changes)
    {
        const string controllerPrefix = "__ControllerOption__";
        var resources = new Dictionary<string, object>();
        var controllers = new Dictionary<string, object>();
        foreach (var row in TaskItemViewModels)
        {
            if (!row.IsResourceOptionItem || row.ResourceItem?.SelectOptions is not { } options) continue;
            var name = row.ResourceItem.Name ?? "";
            if (name == "__GlobalOption__") changes[ConfigurationKeys.GlobalOptionItems] = options;
            else if (name.StartsWith(controllerPrefix, StringComparison.Ordinal)) controllers[name[controllerPrefix.Length..]] = options;
            else resources[name] = options;
        }
        if (controllers.Count > 0) changes[ConfigurationKeys.ControllerOptionItems] = controllers;
        changes[ConfigurationKeys.ResourceOptionItems] = resources;
    }
}
